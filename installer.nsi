; StickTwin setup. Installs normally, or just puts a portable copy in a folder.
; Switches: /S silent, /PORTABLE portable copy, /NODESKTOP no desktop shortcut, /STIX add the helper, /D=folder (must be last)
Unicode true
!include MUI2.nsh
!include FileFunc.nsh
!include LogicLib.nsh
!include nsDialogs.nsh
!include Sections.nsh
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\StickTwin"
!define MUTEX "StickTwin.SingleInstance"
Name "StickTwin"
OutFile "out\StickTwin-Setup.exe"
InstallDir "$PROGRAMFILES64\StickTwin"
RequestExecutionLevel admin
ManifestDPIAware true
SetCompressor /SOLID lzma
BrandingText "StickTwin ${VERSION}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey ProductName "StickTwin"
VIAddVersionKey ProductVersion "${VERSION}"
VIAddVersionKey FileVersion "${VERSION}"
VIAddVersionKey FileDescription "StickTwin setup"
VIAddVersionKey LegalCopyright "StickTwin"

Var Portable
Var AutoDir      ; the folder setup suggested, so a folder the person picked is never replaced
Var NormalDir
Var RadioNormal
Var RadioPortable

!define MUI_ICON "src\app.ico"
!define MUI_UNICON "src\app.ico"
!define MUI_ABORTWARNING
Page custom ChoicePage ChoiceLeave
!define MUI_DIRECTORYPAGE_TEXT_TOP "Choose the folder for StickTwin. To use another folder or drive, click Browse."
!insertmacro MUI_PAGE_DIRECTORY
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipIfPortable
!define MUI_COMPONENTSPAGE_NODESC
!define MUI_COMPONENTSPAGE_TEXT_TOP "Choose what to add."
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_NOAUTOCLOSE
!define MUI_FINISHPAGE_TITLE "StickTwin is ready"
!define MUI_FINISHPAGE_TEXT "StickTwin is in:$\r$\n$INSTDIR"
!define MUI_FINISHPAGE_RUN "$INSTDIR\StickTwin.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Open StickTwin now"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

; Never close the app by force: it could be in the middle of writing a USB.
!macro WaitForClose un
Function ${un}WaitForClose
  again:
  System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "${MUTEX}") p .r0'
  ${If} $0 P<> 0
    System::Call 'kernel32::CloseHandle(p r0)'
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "StickTwin is open. Let any copy finish, close it, then click Retry.$\r$\n$\r$\nIf you can't see it, look for its icon near the clock, right-click it and choose Exit." /SD IDCANCEL IDRETRY again
    SetErrorLevel 3
    Quit
  ${EndIf}
FunctionEnd
!macroend
!insertmacro WaitForClose ""
!insertmacro WaitForClose "un."

Section "StickTwin" SecApp
  SectionIn RO
  SetOutPath "$INSTDIR"
  ClearErrors
  File "out\StickTwin.exe"
  File "out\README.txt"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "StickTwin couldn't be saved in that folder. Run setup again and choose another one." /SD IDOK
    SetErrorLevel 2
    Quit
  ${EndIf}
  ${If} $Portable == 0
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    WriteRegStr HKLM "${KEY}" "DisplayName" "StickTwin"
    WriteRegStr HKLM "${KEY}" "DisplayVersion" "${VERSION}"
    WriteRegStr HKLM "${KEY}" "Publisher" "StickTwin"
    WriteRegStr HKLM "${KEY}" "DisplayIcon" "$INSTDIR\StickTwin.exe"
    WriteRegStr HKLM "${KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKLM "${KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegStr HKLM "${KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
    WriteRegStr HKLM "${KEY}" "URLInfoAbout" "https://github.com/Goilath-Grouper/Sticktwin"
    WriteRegDWORD HKLM "${KEY}" "NoModify" 1
    WriteRegDWORD HKLM "${KEY}" "NoRepair" 1
    WriteRegDWORD HKLM "${KEY}" "EstimatedSize" 250
  ${EndIf}
SectionEnd

Section "Start menu shortcut" SecMenu
  ${If} $Portable == 0
    CreateShortcut "$SMPROGRAMS\StickTwin.lnk" "$INSTDIR\StickTwin.exe"
  ${EndIf}
SectionEnd

Section "Desktop shortcut" SecDesk
  ${If} $Portable == 0
    CreateShortcut "$DESKTOP\StickTwin.lnk" "$INSTDIR\StickTwin.exe"
  ${EndIf}
SectionEnd

Section /o "Stix, a helper with a voice (downloads 86 MB later)" SecStix
  ${If} $Portable == 0
    WriteRegDWORD HKLM "${KEY}" "Stix" 1
  ${EndIf}
SectionEnd

Function .onInit
  SetRegView 64
  StrCpy $NormalDir "$PROGRAMFILES64\StickTwin"
  ReadRegStr $0 HKLM "${KEY}" "InstallLocation"
  ${If} $0 != ""
    StrCpy $1 $NormalDir
    StrCpy $NormalDir $0
    ${If} $INSTDIR == $1
      StrCpy $INSTDIR $0
    ${EndIf}
  ${EndIf}
  StrCpy $AutoDir $NormalDir
  StrCpy $Portable 0
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/PORTABLE" $1
  ${IfNot} ${Errors}
    StrCpy $Portable 1
  ${EndIf}
  ClearErrors
  ${GetOptions} $0 "/NODESKTOP" $1
  ${IfNot} ${Errors}
    !insertmacro UnselectSection ${SecDesk}
  ${EndIf}
  ClearErrors
  ${GetOptions} $0 "/STIX" $1
  ${IfNot} ${Errors}
    !insertmacro SelectSection ${SecStix}
  ${EndIf}
  Call Suggest
  ${If} ${Silent}
    Call ApplyMode
  ${EndIf}
  Call WaitForClose
FunctionEnd

Function Suggest
  ; Portable copies go on this person's own desktop unless they choose somewhere else, such as a USB stick.
  ${If} $INSTDIR == $AutoDir
    ${If} $Portable == 1
      SetShellVarContext current
      StrCpy $INSTDIR "$DESKTOP\StickTwin"
    ${Else}
      StrCpy $INSTDIR $NormalDir
    ${EndIf}
    StrCpy $AutoDir $INSTDIR
  ${EndIf}
FunctionEnd

Function ApplyMode
  ${If} $Portable == 1
    SetShellVarContext current
  ${Else}
    SetShellVarContext all
  ${EndIf}
FunctionEnd

Function ChoicePage
  !insertmacro MUI_HEADER_TEXT "Set up StickTwin ${VERSION}" "Choose how you want to use it."
  nsDialogs::Create 1018
  Pop $0
  ${NSD_CreateRadioButton} 0 6u 100% 12u "&Install on this PC (recommended)"
  Pop $RadioNormal
  ${NSD_AddStyle} $RadioNormal ${WS_GROUP}
  ${NSD_CreateLabel} 14u 20u 280u 20u "Adds shortcuts, and you can remove it from Windows Settings like any other app."
  Pop $0
  ${NSD_CreateRadioButton} 0 52u 100% 12u "&Portable copy"
  Pop $RadioPortable
  ${NSD_CreateLabel} 14u 66u 280u 28u "Only puts the app in a folder you choose, such as one on a USB stick. No shortcuts and nothing added to Windows. To remove it, delete the folder."
  Pop $0
  ${NSD_CreateLabel} 0 112u 100% 12u "Both kinds can update themselves."
  Pop $0
  ${If} $Portable == 1
    ${NSD_Check} $RadioPortable
  ${Else}
    ${NSD_Check} $RadioNormal
  ${EndIf}
  nsDialogs::Show
FunctionEnd

Function ChoiceLeave
  ${NSD_GetState} $RadioPortable $0
  ${If} $0 == ${BST_CHECKED}
    StrCpy $Portable 1
  ${Else}
    StrCpy $Portable 0
  ${EndIf}
  Call Suggest
  Call ApplyMode
FunctionEnd

Function SkipIfPortable
  ${If} $Portable == 1
    Abort
  ${EndIf}
FunctionEnd

Function un.onInit
  SetRegView 64
  SetShellVarContext all
  Call un.WaitForClose
FunctionEnd

Section "Uninstall"
  ; Only StickTwin's own files, so image files saved in this folder are kept.
  Delete "$INSTDIR\StickTwin.exe"
  Delete "$INSTDIR\StickTwin.exe.old"
  Delete "$INSTDIR\StickTwin.exe.new"
  Delete "$INSTDIR\README.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\StickTwin.lnk"
  Delete "$DESKTOP\StickTwin.lnk"
  DeleteRegKey HKLM "${KEY}"
  nsExec::Exec '"$SYSDIR\schtasks.exe" /delete /f /tn "StickTwin background"'
  Pop $0
  SetShellVarContext current
  Delete "$APPDATA\StickTwin\settings.json"
  Delete "$APPDATA\StickTwin\logs\StickTwin log *.txt"
  RMDir "$APPDATA\StickTwin\logs"
  Delete "$APPDATA\StickTwin\StickTwin file lists\*.txt"
  RMDir "$APPDATA\StickTwin\StickTwin file lists"
  RMDir "$APPDATA\StickTwin"
  RMDir /r "$LOCALAPPDATA\StickTwin\tools"
  RMDir "$LOCALAPPDATA\StickTwin"
  SetShellVarContext all
  RMDir /r "$APPDATA\StickTwinTools"
  DeleteRegKey HKCU "Software\Classes\*\shell\StickTwin"
  DeleteRegKey HKCU "Software\Classes\Directory\shell\StickTwin"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.zip\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.7z\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.rar\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.tar\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.gz\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.tgz\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.bz2\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.xz\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.zst\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.cab\shell\StickTwinExtract"
  DeleteRegKey HKCU "Software\Classes\SystemFileAssociations\.iso\shell\StickTwinExtract"
SectionEnd
