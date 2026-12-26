using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TempPulse
{
    internal enum SignedRefusal { None, Signature, Format, Identity, Tag, Version, Sequence, Time, Pending, File }

    /// <summary>What the installed client knows. A value that is unknown stays null and refuses the update.</summary>
    internal sealed class SignedSituation
    {
        public string Product, Channel, Architecture, InstalledVersion;
        public long? ApprovedSequence;
        public DateTime? UtcNow;
        public bool UpdatePending;
    }

    /// <summary>
    /// EXPERIMENT (T-45), not connected to the updater: decides whether a signed manifest allows one downloaded file.
    /// It only computes: no file, registry, network or process, and no key of its own; the caller passes the trusted ones.
    ///
    /// The manifest is at most 1024 bytes of ASCII, exactly these lines in this order, each ended by one LF:
    ///   vitals-release 1
    ///   product=Vitals PC
    ///   channel=beta
    ///   arch=x64
    ///   version=0.9.2                      three numbers without leading zeros
    ///   tag=v0.9.2                         always "v" + version
    ///   sequence=42                        1 to 18 digits, higher with every release
    ///   not-before=2026-01-10T12:00:00Z    included
    ///   not-after=2026-02-10T12:00:00Z     excluded
    ///   key=(SHA-256 of modulus + exponent of the signing key)
    ///   exe=Vitals.exe (bytes) (SHA-256)
    ///   zip=Vitals-PC-v0.9.2.zip (bytes) (SHA-256)
    /// The signature is separate: RSA PKCS#1 v1.5 with SHA-256 over exactly these bytes, key of 2048 to 4096 bits.
    /// </summary>
    internal sealed class SignedRelease
    {
        private const int MaxManifestBytes = 1024;
        private const string FileFormat = @" ([1-9][0-9]{0,7}) ([0-9a-f]{64})\n";
        private const string Format =
            @"\Avitals-release 1\nproduct=([ -~]+)\nchannel=([!-~]+)\narch=([!-~]+)\n" +
            @"version=((?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2})\ntag=([!-~]+)\nsequence=([1-9][0-9]{0,17})\n" +
            @"not-before=([0-9TZ:-]{20})\nnot-after=([0-9TZ:-]{20})\nkey=([0-9a-f]{64})\n" +
            "exe=Vitals\\.exe" + FileFormat + "zip=([!-~]+)" + FileFormat + @"\z";

        public SignedRefusal Refusal;
        /// <summary>Only when accepted: the verified EXE, also when the file was the ZIP. Use these bytes, do not read the file again.</summary>
        public byte[] Exe;
        public Version Version;
        public long Sequence;

        /// <summary>The time counts when this is called: call it again right before the files are exchanged.</summary>
        internal static SignedRelease Check(byte[] manifest, byte[] signature, RSAParameters[] trustedKeys, SignedSituation now, string tag, string fileName, byte[] file)
        {
            // Nothing of the text is looked at before the signature is right.
            string signer = manifest == null || manifest.Length == 0 || manifest.Length > MaxManifestBytes ? null : FindSigner(manifest, signature, trustedKeys);
            if (signer == null) return Refuse(manifest != null && manifest.Length > MaxManifestBytes ? SignedRefusal.Format : SignedRefusal.Signature);

            Match m = Regex.Match(Encoding.GetEncoding(28591).GetString(manifest), Format, RegexOptions.CultureInvariant);
            DateTime from, until;
            if (!m.Success || !TryTime(m.Groups[7].Value, out from) || !TryTime(m.Groups[8].Value, out until) || from >= until)
                return Refuse(SignedRefusal.Format);
            if (m.Groups[9].Value != signer) return Refuse(SignedRefusal.Signature);

            if (m.Groups[1].Value != now.Product || m.Groups[2].Value != now.Channel || m.Groups[3].Value != now.Architecture)
                return Refuse(SignedRefusal.Identity);

            string signedTag = m.Groups[5].Value, zipName = m.Groups[12].Value;
            if (signedTag != "v" + m.Groups[4].Value || signedTag != tag || zipName != "Vitals-PC-" + signedTag + ".zip")
                return Refuse(SignedRefusal.Tag);

            // Only the numbers count: another build of the installed version is not newer here.
            Version version = Version.Parse(m.Groups[4].Value), installed;
            if (!UpdateChecker.TryParseLooseVersion(now.InstalledVersion, out installed) || version <= installed)
                return Refuse(SignedRefusal.Version);

            long sequence = long.Parse(m.Groups[6].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            if (!now.ApprovedSequence.HasValue || now.ApprovedSequence.Value < 0 || sequence <= now.ApprovedSequence.Value)
                return Refuse(SignedRefusal.Sequence);

            if (!now.UtcNow.HasValue || now.UtcNow.Value.Kind != DateTimeKind.Utc || now.UtcNow.Value < from || now.UtcNow.Value >= until)
                return Refuse(SignedRefusal.Time);
            if (now.UpdatePending) return Refuse(SignedRefusal.Pending);

            int exeLength = int.Parse(m.Groups[10].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            string exeHash = m.Groups[11].Value;
            byte[] exe = null;
            if (fileName == "Vitals.exe") exe = file;
            else if (fileName == zipName && Matches(file, int.Parse(m.Groups[13].Value, NumberStyles.None, CultureInfo.InvariantCulture), m.Groups[14].Value))
                exe = OnlyExe(file, exeLength);
            if (!Matches(exe, exeLength, exeHash)) return Refuse(SignedRefusal.File);

            return new SignedRelease { Exe = exe, Version = version, Sequence = sequence };
        }

        /// <summary>SHA-256 of modulus and exponent. Made from the key itself, so a manifest cannot give a key another name.</summary>
        internal static string KeyId(RSAParameters key)
        {
            var bytes = new byte[key.Modulus.Length + key.Exponent.Length];
            key.Modulus.CopyTo(bytes, 0);
            key.Exponent.CopyTo(bytes, key.Modulus.Length);
            return Sha256(bytes);
        }

        private static SignedRelease Refuse(SignedRefusal why) { return new SignedRelease { Refusal = why }; }

        private static string FindSigner(byte[] manifest, byte[] signature, RSAParameters[] trustedKeys)
        {
            if (signature == null || trustedKeys == null) return null;
            foreach (RSAParameters key in trustedKeys)
            {
                if (key.Modulus == null || key.Exponent == null || key.Modulus.Length < 256 || key.Modulus.Length > 512) continue;
                try
                {
                    // Provider 24 knows SHA-256 on every Windows; only the public half goes in, nothing is stored.
                    using (var rsa = new RSACryptoServiceProvider(new CspParameters(24)))
                    {
                        rsa.PersistKeyInCsp = false;
                        rsa.ImportParameters(new RSAParameters { Modulus = key.Modulus, Exponent = key.Exponent });
                        if (rsa.VerifyData(manifest, "SHA256", signature)) return KeyId(key);
                    }
                }
                catch (CryptographicException) { }
            }
            return null;
        }

        private static bool TryTime(string text, out DateTime utc)
        {
            return DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc);
        }

        private static bool Matches(byte[] data, int length, string sha256)
        {
            return data != null && data.Length == length && Sha256(data) == sha256;
        }

        private static string Sha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>The content of a ZIP that has Vitals.exe and nothing else, never more than the signed length.</summary>
        private static byte[] OnlyExe(byte[] zipBytes, int length)
        {
            try
            {
                using (var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read))
                {
                    if (zip.Entries.Count != 1 || zip.Entries[0].FullName != "Vitals.exe") return null;
                    var exe = new byte[length];
                    using (Stream s = zip.Entries[0].Open())
                    {
                        int got = 0, n;
                        while (got < length && (n = s.Read(exe, got, length - got)) > 0) got += n;
                        return got == length && s.ReadByte() < 0 ? exe : null;
                    }
                }
            }
            catch (InvalidDataException) { return null; }
        }
    }
}
