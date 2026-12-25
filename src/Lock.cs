// Password-locked backups: AES-256 with a tamper check on every piece.
// File: magic, iterations, salt, password check, then pieces of [length][last?][iv][data][check].
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace StickTwin
{
    public class WrongPasswordException : CloneException { public WrongPasswordException() : base("That password doesn't match this backup.") { } }

    static class LockKeys
    {
        public static void Make(string password, byte[] salt, int rounds, out byte[] enc, out byte[] mac)
        {
            using (var k = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, rounds, HashAlgorithmName.SHA256))
            { enc = k.GetBytes(32); mac = k.GetBytes(32); }
        }
        public static byte[] Check(HMACSHA256 h, byte[] salt, int rounds)
        {
            var b = new byte[28];
            Encoding.ASCII.GetBytes(LockStream.Magic).CopyTo(b, 0); BitConverter.GetBytes(rounds).CopyTo(b, 8); salt.CopyTo(b, 12);
            return h.ComputeHash(b);
        }
        public static byte[] Sign(HMACSHA256 h, long index, byte[] head, byte[] iv, byte[] data, int n)
        {
            h.Initialize();
            h.TransformBlock(BitConverter.GetBytes(index), 0, 8, null, 0);
            h.TransformBlock(head, 0, 5, null, 0); h.TransformBlock(iv, 0, 16, null, 0);
            h.TransformFinalBlock(data, 0, n);
            return h.Hash;
        }
        public static bool Same(byte[] a, byte[] b) { int d = a.Length ^ b.Length; for (int i = 0; i < a.Length && i < b.Length; i++) d |= a[i] ^ b[i]; return d == 0; }
        public static Aes NewAes(byte[] key) { var a = new AesCryptoServiceProvider { KeySize = 256, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 }; a.Key = key; return a; }
    }

    public class LockStream : Stream
    {
        public const string Magic = "STLOCK01";
        const int Rounds = 600000, Piece = 1 << 20;
        readonly Stream o; readonly Aes aes; readonly HMACSHA256 mac; readonly RandomNumberGenerator rng = new RNGCryptoServiceProvider();
        readonly byte[] buf = new byte[Piece]; int have; long index; bool done;

        public LockStream(Stream o, string password)
        {
            this.o = o;
            var salt = new byte[16]; rng.GetBytes(salt);
            byte[] k, m; LockKeys.Make(password, salt, Rounds, out k, out m);
            aes = LockKeys.NewAes(k); mac = new HMACSHA256(m);
            o.Write(Encoding.ASCII.GetBytes(Magic), 0, 8); o.Write(BitConverter.GetBytes(Rounds), 0, 4); o.Write(salt, 0, 16);
            o.Write(LockKeys.Check(mac, salt, Rounds), 0, 32);
        }
        void Put(bool last)
        {
            var iv = new byte[16]; rng.GetBytes(iv);
            byte[] ct; using (var e = aes.CreateEncryptor(aes.Key, iv)) ct = e.TransformFinalBlock(buf, 0, have);
            var head = new byte[5]; BitConverter.GetBytes(ct.Length).CopyTo(head, 0); head[4] = (byte)(last ? 1 : 0);
            o.Write(head, 0, 5); o.Write(iv, 0, 16); o.Write(ct, 0, ct.Length);
            o.Write(LockKeys.Sign(mac, index++, head, iv, ct, ct.Length), 0, 32); have = 0;
        }
        public override void Write(byte[] b, int at, int n)
        {
            while (n > 0) { int c = Math.Min(n, Piece - have); Buffer.BlockCopy(b, at, buf, have, c); have += c; at += c; n -= c; if (have == Piece) Put(false); }
        }
        protected override void Dispose(bool d) { if (d && !done) { done = true; Put(true); aes.Dispose(); mac.Dispose(); rng.Dispose(); } base.Dispose(d); }
        public override void Flush() { }
        public override bool CanRead { get { return false; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return true; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override int Read(byte[] b, int o, int n) { throw new NotSupportedException(); }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
    }

    public class UnlockStream : Stream
    {
        readonly Stream i; readonly Aes aes; readonly HMACSHA256 mac; byte[] piece = new byte[0]; int at; long index; bool last;
        static CloneException Bad() { return new CloneException("The locked backup is damaged or incomplete."); }

        public UnlockStream(Stream i, string password)
        {
            this.i = i;
            var h = Need(28 + 32); var salt = new byte[16]; var check = new byte[32];
            int rounds = BitConverter.ToInt32(h, 8); Array.Copy(h, 12, salt, 0, 16); Array.Copy(h, 28, check, 0, 32);
            if (Encoding.ASCII.GetString(h, 0, 8) != LockStream.Magic || rounds < 1000 || rounds > 10000000) throw Bad();
            byte[] k, m; LockKeys.Make(password ?? "", salt, rounds, out k, out m);
            mac = new HMACSHA256(m); aes = LockKeys.NewAes(k);
            if (!LockKeys.Same(LockKeys.Check(mac, salt, rounds), check)) throw new WrongPasswordException();
        }
        byte[] Need(int n) { var b = new byte[n]; if (Streams.Fill(i, b, n) != n) throw Bad(); return b; }

        public override int Read(byte[] b, int o, int n)
        {
            while (at == piece.Length)
            {
                if (last || n == 0) return 0;
                var head = Need(5); int len = BitConverter.ToInt32(head, 0);
                if (len < 16 || len > (1 << 20) + 16) throw Bad();
                var iv = Need(16); var ct = Need(len); var sum = Need(32);
                if (!LockKeys.Same(LockKeys.Sign(mac, index++, head, iv, ct, len), sum)) throw Bad();
                using (var d = aes.CreateDecryptor(aes.Key, iv)) piece = d.TransformFinalBlock(ct, 0, len);
                at = 0; last = head[4] == 1;
            }
            int c = Math.Min(n, piece.Length - at); Buffer.BlockCopy(piece, at, b, o, c); at += c; return c;
        }
        protected override void Dispose(bool d) { if (d) { aes.Dispose(); mac.Dispose(); } base.Dispose(d); }
        public override void Flush() { }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Write(byte[] b, int o, int n) { throw new NotSupportedException(); }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
    }
}
