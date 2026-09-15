using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MySqlBackup.RawBytes
{
    internal static class Authentication
    {
        internal static byte[] Scramble(string plugin, string password, byte[] seed)
        {
            if (plugin != "mysql_native_password" && plugin != "caching_sha2_password")
                throw new NotSupportedException("Unsupported authentication plugin: " + plugin);
            if (string.IsNullOrEmpty(password)) return new byte[0];
            using (HashAlgorithm hash = plugin == "mysql_native_password" ? (HashAlgorithm)SHA1.Create() : SHA256.Create())
            {
                byte[] first = hash.ComputeHash(Encoding.UTF8.GetBytes(password));
                byte[] second = hash.ComputeHash(first);
                byte[] combined = new byte[second.Length + seed.Length];
                bool native = plugin == "mysql_native_password";
                Buffer.BlockCopy(seed, 0, combined, native ? 0 : second.Length, seed.Length);
                Buffer.BlockCopy(second, 0, combined, native ? seed.Length : 0, second.Length);
                byte[] last = hash.ComputeHash(combined);
                for (int i = 0; i < first.Length; i++) first[i] ^= last[i];
                return first;
            }
        }

        internal static byte[] Encrypt(string password, byte[] seed, string pem)
        {
            if (seed.Length == 0) throw new InvalidDataException("Empty authentication seed.");
            byte[] value = Encoding.UTF8.GetBytes(password + "\0");
            for (int i = 0; i < value.Length; i++) value[i] ^= seed[i % seed.Length];
            using (RSA rsa = ReadKey(pem))
                return rsa.Encrypt(value, RSAEncryptionPadding.OaepSHA1);
        }

        static RSA ReadKey(string pem)
        {
            const string begin = "-----BEGIN PUBLIC KEY-----", end = "-----END PUBLIC KEY-----";
            int a = pem.IndexOf(begin, StringComparison.Ordinal), b = pem.IndexOf(end, StringComparison.Ordinal);
            if (a < 0 || b <= a) throw new InvalidDataException("Expected a SubjectPublicKeyInfo RSA public key.");
            byte[] der = Convert.FromBase64String(pem.Substring(a + begin.Length, b - a - begin.Length));
            var root = new Cursor(der, der.Length);
            Cursor seq = Element(ref root, 0x30);
            Cursor algorithm = Element(ref seq, 0x30);
            Cursor oid = Element(ref algorithm, 6);
            byte[] rsaOid = { 42, 134, 72, 134, 247, 13, 1, 1, 1 };
            if (oid.End - oid.Position != rsaOid.Length) throw new InvalidDataException("Not an RSA key.");
            foreach (byte x in rsaOid) if (oid.Byte() != x) throw new InvalidDataException("Not an RSA key.");
            Cursor bits = Element(ref seq, 3);
            if (bits.Byte() != 0) throw new InvalidDataException("Invalid RSA bit string.");
            Cursor key = Element(ref bits, 0x30);
            Cursor modulus = Element(ref key, 2), exponent = Element(ref key, 2);
            RSA result = RSA.Create();
            try
            {
                result.ImportParameters(new RSAParameters { Modulus = Integer(ref modulus), Exponent = Integer(ref exponent) });
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        static byte[] Integer(ref Cursor c)
        {
            c.Require(1);
            if (c.Data[c.Position] == 0) c.Skip(1);
            return c.Bytes(c.End - c.Position);
        }
        static Cursor Element(ref Cursor c, byte tag)
        {
            if (c.Byte() != tag) throw new InvalidDataException("Invalid RSA DER tag.");
            int n = c.Byte();
            if (n >= 128)
            {
                int octets = n & 127; n = 0;
                if (octets == 0 || octets > 4) throw new InvalidDataException("Invalid RSA DER length.");
                for (int i = 0; i < octets; i++) n = checked(n * 256 + c.Byte());
            }
            c.Require(n);
            var child = new Cursor(c.Data, c.Position + n) { Position = c.Position };
            c.Skip(n); return child;
        }
    }
}
