using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace StickTwin
{
    static class Theme
    {
        public static bool Dark;
        static Color C(int light, int dark) { return Color.FromArgb(255, Color.FromArgb(Dark ? dark : light)); }
        public static Color Back { get { return C(0xF3F5F7, 0x181C20); } }
        public static Color Side { get { return C(0xE6EBEF, 0x121518); } }
        public static Color Card { get { return C(0xFFFFFF, 0x242A30); } }
        public static Color Line { get { return C(0xC9D1D8, 0x3C454E); } }
        public static Color Ink { get { return C(0x1B242E, 0xE8EDF1); } }
        public static Color Soft { get { return C(0x5B6774, 0xA3AFBA); } }
        public static Color Accent { get { return C(0x0B6B75, 0x14808C); } }
        public static Color Link { get { return C(0x0B6B75, 0x5CC7D3); } }
        public static Color Danger { get { return C(0xB02A24, 0xFF8A80); } }
        public static Color Good { get { return C(0x18703E, 0x7BD89B); } }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int n);
        public static void TitleBar(Form f) { int on = Dark ? 1 : 0; try { if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref on, 4); } catch (Exception) { } }

        /// <summary>Colours a window and everything in it. A control's Tag says when it isn't plain text.</summary>
        public static void Apply(Control c)
        {
            string tag = c.Tag as string;
            if (c is Form) { c.BackColor = Back; c.ForeColor = Ink; }
            else if (tag == "side") c.BackColor = Side;
            else if (c is Button)
            {
                var b = (Button)c; b.FlatStyle = FlatStyle.Flat; b.UseVisualStyleBackColor = false;
                if (tag != "nav") { b.BackColor = Card; b.ForeColor = Ink; b.FlatAppearance.BorderColor = Line; }
            }
            else if (c is LinkLabel) { var l = (LinkLabel)c; l.LinkColor = Link; l.ActiveLinkColor = Link; l.DisabledLinkColor = Soft; l.ForeColor = Soft; }
            else if (c is ComboBox || c is ListView || c is TextBoxBase || c is ListBox || c is NumericUpDown) { c.BackColor = Card; c.ForeColor = Ink; }
            else if (tag == "soft") c.ForeColor = Soft;
            else if (tag == "danger") c.ForeColor = Danger;
            else if (c is Label || c is CheckBox || c is RadioButton) c.ForeColor = Ink;
            foreach (Control k in c.Controls) Apply(k);
            c.Invalidate();
        }
    }

    /// <summary>Windows draws greyed-out text too dark for the dark theme, so these redraw it.</summary>
    static class Grey
    {
        public static void Text(Control c, Graphics g, Rectangle r, TextFormatFlags how)
        {
            using (var b = new SolidBrush(c.BackColor)) g.FillRectangle(b, r);
            TextRenderer.DrawText(g, c.Text.Replace("&", ""), c.Font, r, Theme.Soft, how | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
        public static Rectangle AfterBox(Control c) { int x; using (var g = c.CreateGraphics()) x = CheckBoxRenderer.GetGlyphSize(g, System.Windows.Forms.VisualStyles.CheckBoxState.UncheckedNormal).Width + 3; return new Rectangle(x, 0, c.Width - x, c.Height); }
    }
    class Btn : Button { protected override void OnPaint(PaintEventArgs e) { base.OnPaint(e); if (!Enabled && Tag as string != "nav") Grey.Text(this, e.Graphics, Rectangle.Inflate(ClientRectangle, -2, -2), TextFormatFlags.HorizontalCenter); } }
    class Chk : CheckBox { protected override void OnPaint(PaintEventArgs e) { base.OnPaint(e); if (!Enabled) Grey.Text(this, e.Graphics, Grey.AfterBox(this), TextFormatFlags.Left); } }
    class Rad : RadioButton { protected override void OnPaint(PaintEventArgs e) { base.OnPaint(e); if (!Enabled) Grey.Text(this, e.Graphics, Grey.AfterBox(this), TextFormatFlags.Left); } }

    class Bar : Control
    {
        double v;
        public Bar() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }
        public double Value { get { return v; } set { v = Math.Max(0, Math.Min(1, value)); Invalidate(); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Line);
            using (var b = new SolidBrush(Theme.Link)) e.Graphics.FillRectangle(b, 0, 0, (int)(Width * v), Height);
        }
    }

    /// <summary>Drop-down of drives, drawn by hand so it is readable in both themes and while disabled.</summary>
    class Picker : ComboBox
    {
        public Picker() { DropDownStyle = ComboBoxStyle.DropDownList; FlatStyle = FlatStyle.Flat; DrawMode = DrawMode.OwnerDrawFixed; ItemHeight = 22; }
        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            bool hot = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
            using (var b = new SolidBrush(hot ? Theme.Accent : Theme.Card)) e.Graphics.FillRectangle(b, e.Bounds);
            string t = e.Index >= 0 ? Items[e.Index].ToString() : Items.Count > 0 ? "Pick a USB" : "No USB found";
            TextRenderer.DrawText(e.Graphics, t, Font, e.Bounds, hot ? Color.White : e.Index < 0 || !Enabled ? Theme.Soft : Theme.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        public UsbDrive Drive { get { return SelectedItem as UsbDrive; } }
    }

    static class Ask
    {
        static Form Box(IWin32Window owner, string title, int h)
        {
            return new Form { Text = title, ClientSize = new Size(400, h), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, Font = new Font("Segoe UI", 9.75f), AutoScaleDimensions = new SizeF(96, 96), AutoScaleMode = AutoScaleMode.Dpi };
        }
        /// <summary>Null when cancelled.</summary>
        public static string Password(IWin32Window owner, bool make, string why = null)
        {
            using (var f = Box(owner, make ? "Choose a password" : "Password needed", make ? 210 : 140))
            {
                var note = new Label { Location = new Point(16, 12), Size = new Size(368, make ? 44 : 24), Text = make ? "You'll need this to open the file. If you forget it, nobody can get the files back, including this app." : why ?? "This backup is locked. Type its password." };
                var a = new TextBox { Location = new Point(18, make ? 64 : 44), Width = 364, UseSystemPasswordChar = true, AccessibleName = "Password" };
                var b = new TextBox { Location = new Point(18, 122), Width = 364, UseSystemPasswordChar = true, Visible = make, AccessibleName = "Password again" };
                var l = new Label { Location = new Point(16, 98), Size = new Size(360, 22), Text = "Type it again", Visible = make };
                var ok = new Btn { Text = "OK", Size = new Size(90, 32), Location = new Point(196, make ? 164 : 94), Enabled = false, DialogResult = DialogResult.OK };
                var no = new Btn { Text = "Cancel", Size = new Size(90, 32), Location = new Point(292, make ? 164 : 94), DialogResult = DialogResult.Cancel };
                EventHandler check = (s, e) => { ok.Enabled = a.Text != "" && (!make || a.Text == b.Text); l.Text = make && b.Text != "" && a.Text != b.Text ? "Type it again (they don't match yet)" : "Type it again"; };
                a.TextChanged += check; b.TextChanged += check;
                f.Controls.AddRange(new Control[] { note, a, l, b, ok, no }); f.AcceptButton = ok; f.CancelButton = no; Theme.Apply(f); Theme.TitleBar(f);
                return f.ShowDialog(owner) == DialogResult.OK ? a.Text : null;
            }
        }
    }

    /// <summary>Looks inside a backup and saves chosen files from it.</summary>
    class BrowseForm : Form
    {
        readonly ListView list = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None };
        readonly ComboBox parts = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        readonly Label where = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        readonly Button up, save; readonly List<Volume> vols; readonly Stack<Entry> path = new Stack<Entry>(); bool busy; CancellationTokenSource stop;

        public BrowseForm(string name, List<Volume> vols)
        {
            this.vols = vols; Text = "Inside " + name; Font = new Font("Segoe UI", 9.75f); AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(700, 480); StartPosition = FormStartPosition.CenterParent; ShowInTaskbar = false; MinimizeBox = false;
            up = new Btn { Text = "Up", Dock = DockStyle.Fill }; save = new Btn { Text = "Save selected files…", Dock = DockStyle.Fill };
            var t = new TableLayoutPanel { Dock = DockStyle.Top, Height = 44, ColumnCount = 4, Padding = new Padding(6, 5, 6, 5) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60)); t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170)); t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
            t.Controls.Add(up, 0, 0); t.Controls.Add(parts, 1, 0); t.Controls.Add(where, 2, 0); t.Controls.Add(save, 3, 0);
            list.Columns.Add("Name", 400); list.Columns.Add("Size", 100, HorizontalAlignment.Right); list.Columns.Add("Changed", 160);
            Controls.Add(list); Controls.Add(t);
            foreach (var v in vols) parts.Items.Add((v.Label == "" ? "Partition" : v.Label) + " (" + v.Kind + ")");
            parts.SelectedIndexChanged += (s, e) => { path.Clear(); Open(vols[parts.SelectedIndex].Root); };
            up.Click += (s, e) => { if (path.Count > 1) { path.Pop(); var d = path.Pop(); Open(d); } };
            list.ItemActivate += (s, e) => { var x = Picked(); if (x.Count == 1 && x[0].IsDir) Open(x[0]); };
            list.SelectedIndexChanged += (s, e) => { save.Enabled = busy || list.SelectedItems.Count > 0; };
            save.Click += (s, e) => { if (busy) stop.Cancel(); else SaveFiles(); };
            FormClosing += (s, e) => { if (busy) { stop.Cancel(); e.Cancel = true; } };
            Theme.Apply(this); Theme.TitleBar(this);
            Load += (s, e) => { float k = ClientSize.Width / 700f; foreach (ColumnHeader c in list.Columns) c.Width = (int)(c.Width * k); parts.SelectedIndex = 0; };
        }
        List<Entry> Picked() { return list.SelectedItems.Cast<ListViewItem>().Select(i => (Entry)i.Tag).ToList(); }
        Volume Vol { get { return vols[parts.SelectedIndex]; } }

        void Open(Entry d)
        {
            if (busy) return;
            List<Entry> l;
            try { Cursor = Cursors.WaitCursor; l = Vol.List(d); }
            catch (Exception e) { MessageBox.Show(this, "This folder couldn't be read: " + e.Message, "StickTwin"); return; }
            finally { Cursor = Cursors.Default; }
            path.Push(d); up.Enabled = path.Count > 1; where.Text = "\\" + string.Join("\\", path.Reverse().Skip(1).Select(x => x.Name).ToArray());
            list.BeginUpdate(); list.Items.Clear();
            foreach (var e in l.OrderBy(x => !x.IsDir).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
                list.Items.Add(new ListViewItem(new[] { e.IsDir ? "[" + e.Name + "]" : e.Name, e.IsDir ? "" : Text_(e.Size), e.Modified.HasValue ? e.Modified.Value.ToString("g") : "" }) { Tag = e });
            list.EndUpdate(); save.Enabled = false;
        }
        static string Text_(long b) { return StickTwin.Text.Size(b); }

        async void SaveFiles()
        {
            string to;
            using (var d = new FolderBrowserDialog { Description = "Where should the files go?" }) { if (d.ShowDialog(this) != DialogResult.OK) return; to = d.SelectedPath; }
            var items = Picked(); var v = Vol; stop = new CancellationTokenSource(); var token = stop.Token; busy = true; save.Text = "Cancel"; up.Enabled = parts.Enabled = false;
            string old = where.Text; var p = new Progress<string>(s => { if (busy) where.Text = s; }); var bad = new List<string>(); int n = 0; string msg;
            try { await System.Threading.Tasks.Task.Run(() => n = Extractor.Save(v, items, to, bad, p, token)); msg = n + (n == 1 ? " file saved." : " files saved."); }
            catch (OperationCanceledException) { msg = "Stopped. Files saved so far were kept."; }
            catch (Exception e) { msg = "Couldn't save the files: " + e.Message; }
            busy = false; save.Text = "Save selected files…"; up.Enabled = path.Count > 1; parts.Enabled = true; where.Text = old;
            if (bad.Count > 0) msg += "\n\n" + bad.Count + " couldn't be read:\n" + string.Join("\n", bad.Take(8).ToArray());
            MessageBox.Show(this, msg, "StickTwin");
        }
    }

    public static class Extractor
    {
        /// <summary>Names come from the image, so anything that could point outside the chosen folder is made harmless.</summary>
        public static string SafeName(string n)
        {
            var bad = Path.GetInvalidFileNameChars().Concat(new[] { '\\', '/', ':' }).ToArray();
            n = new string((n ?? "").Select(c => bad.Contains(c) || c < 32 ? '_' : c).ToArray()).TrimEnd(new[] { ' ', '.' });
            string stem = n.Split(new[] { '.' })[0].Trim().ToUpperInvariant();
            if (n == "" || new[] { "CON", "PRN", "AUX", "NUL" }.Contains(stem) || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])) n = "_" + n;
            return n;
        }
        public static int Save(Volume v, List<Entry> items, string to, List<string> bad, IProgress<string> say, CancellationToken cancel, int depth = 0)
        {
            int n = 0;
            foreach (var e in items)
            {
                cancel.ThrowIfCancellationRequested();
                string name = SafeName(e.Name), at = Path.Combine(to, name); int k = 2;
                if (e.IsDir)
                {
                    if (depth > 60) { bad.Add(e.Name); continue; }
                    List<Entry> inside; try { inside = v.List(e); } catch (VolumeException x) { bad.Add(e.Name + " (" + x.Message + ")"); continue; }
                    Directory.CreateDirectory(at); n += Save(v, inside, at, bad, say, cancel, depth + 1); continue;
                }
                while (File.Exists(at) || Directory.Exists(at)) at = Path.Combine(to, Path.GetFileNameWithoutExtension(name) + " (" + k++ + ")" + Path.GetExtension(name));
                if (say != null) say.Report("Saving " + e.Name);
                bool ok = false;
                try { using (var f = File.Create(at)) v.Extract(e, f, cancel, x => { }); ok = true; n++; if (e.Modified.HasValue) try { File.SetLastWriteTime(at, e.Modified.Value); } catch (Exception) { } }
                catch (VolumeException x) { bad.Add(e.Name + " (" + x.Message + ")"); }
                finally { if (!ok) try { File.Delete(at); } catch (IOException) { } }
            }
            return n;
        }
    }
}
