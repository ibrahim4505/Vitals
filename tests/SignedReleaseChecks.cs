using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using TempPulse;

/// <summary>
/// T-45: the acceptance cases of the signed release manifest (SIGNED-UPDATE-CASES 01-15 and 19).
/// The keys live only in this process: nothing is stored, exported or part of the product.
/// Wrong contents carry a valid signature, so that the rule itself has to refuse them.
/// </summary>
static class SignedReleaseChecks
{
    const string ZipName = "Vitals-PC-v0.9.2.zip";
    static readonly DateTime From = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
    static readonly DateTime Until = new DateTime(2026, 2, 10, 12, 0, 0, DateTimeKind.Utc);

    static Action<bool, string> _check;
    static List<KeyValuePair<bool, string>> _rows;
    static RSACryptoServiceProvider _key, _foreign; // gone from memory when the checks end
    static byte[] _exe, _zip;

    static RSACryptoServiceProvider NewKey(int bits)
    {
        return new RSACryptoServiceProvider(bits, new CspParameters(24)) { PersistKeyInCsp = false };
    }

    static byte[] Bytes(int length, int seed) { var b = new byte[length]; new Random(seed).NextBytes(b); return b; }
    static string Sha(byte[] b) { using (var h = SHA256.Create()) return BitConverter.ToString(h.ComputeHash(b)).Replace("-", "").ToLowerInvariant(); }
    static byte[] Raw(string text) { return Encoding.GetEncoding(28591).GetBytes(text); }
    static byte[] Sign(RSACryptoServiceProvider key, byte[] manifest) { return key.SignData(manifest, "SHA256"); }

    static byte[] Zip(params object[] namesAndContents)
    {
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                for (int i = 0; i < namesAndContents.Length; i += 2)
                    using (Stream s = zip.CreateEntry((string)namesAndContents[i]).Open())
                    {
                        var content = (byte[])namesAndContents[i + 1];
                        s.Write(content, 0, content.Length);
                    }
            return ms.ToArray();
        }
    }

    static string Manifest(RSACryptoServiceProvider key, byte[] exe, byte[] zip)
    {
        return "vitals-release 1\nproduct=Vitals PC\nchannel=beta\narch=x64\nversion=0.9.2\ntag=v0.9.2\nsequence=42\n" +
            "not-before=2026-01-10T12:00:00Z\nnot-after=2026-02-10T12:00:00Z\nkey=" + SignedRelease.KeyId(key.ExportParameters(false)) + "\n" +
            "exe=Vitals.exe " + exe.Length + " " + Sha(exe) + "\nzip=" + ZipName + " " + zip.Length + " " + Sha(zip) + "\n";
    }

    /// <summary>One offer. The defaults are the common example of the plan; a case changes one thing.</summary>
    sealed class Offer
    {
        public string Text = Manifest(_key, _exe, _zip);
        public byte[] Raw, Signature;
        public RSACryptoServiceProvider Signer = _key;
        public RSAParameters[] Trusted = { _key.ExportParameters(false) };
        public string Tag = "v0.9.2", Name = "Vitals.exe";
        public byte[] File = _exe;
        public readonly SignedSituation Now = new SignedSituation
        {
            Product = "Vitals PC", Channel = "beta", Architecture = "x64", InstalledVersion = "0.9.1",
            ApprovedSequence = 41, UtcNow = From.AddDays(1)
        };

        public Offer Zipped(byte[] zip) { File = zip; Name = ZipName; Text = Manifest(_key, _exe, zip); return this; }
        public Offer Change(string old, string replacement)
        {
            if (Text.Split(new[] { old }, StringSplitOptions.None).Length != 2) throw new Exception("not once in the example: " + old);
            Text = Text.Replace(old, replacement);
            return this;
        }
        public SignedRelease Decide()
        {
            byte[] manifest = Raw ?? SignedReleaseChecks.Raw(Text);
            return SignedRelease.Check(manifest, Signature ?? Sign(Signer, manifest), Trusted, Now, Tag, Name, File);
        }
    }

    static void Row(string id, string name, Offer offer, SignedRefusal expected)
    {
        string got;
        bool ok;
        try
        {
            SignedRelease r = offer.Decide();
            // An accepted offer hands over exactly the signed EXE, a refused one nothing at all.
            ok = r.Refusal == expected && (expected == SignedRefusal.None
                ? r.Exe != null && r.Exe.SequenceEqual(_exe) && r.Sequence > 41 && r.Version != null
                : r.Exe == null && r.Version == null && r.Sequence == 0);
            got = r.Refusal == SignedRefusal.None ? "HAZIRLA" : "DUR (" + r.Refusal + ")";
        }
        catch (Exception ex) { ok = false; got = ex.GetType().Name + ": " + ex.Message; }
        _rows.Add(new KeyValuePair<bool, string>(ok, id + " " + name + ": " + got));
    }

    static void Stops(string id, string name, SignedRefusal why, Action<Offer> change)
    {
        var o = new Offer();
        change(o);
        Row(id, name, o, why);
    }

    static void Prepares(string id, string name, Action<Offer> change)
    {
        var o = new Offer();
        change(o);
        Row(id, name, o, SignedRefusal.None);
    }

    public static void Run(Action<bool, string> check)
    {
        _check = check;
        _rows = new List<KeyValuePair<bool, string>>();
        _exe = Bytes(210000, 1);
        _zip = Zip("Vitals.exe", _exe);
        using (_key = NewKey(2048))
        using (_foreign = NewKey(2048))
        {
            Decisions();
            Signatures();
            Files();
            Format();
            Sample();
        }
        foreach (var r in _rows) Console.WriteLine((r.Key ? "ok   " : "FAIL ") + "signed release " + r.Value);
        int failed = _rows.Count(r => !r.Key);
        Console.WriteLine("signed release: {0} cases, {1} failed", _rows.Count, failed);
        foreach (var r in _rows) _check(r.Key, "signed release " + r.Value);
    }

    static void Decisions()
    {
        Prepares("01", "new version, EXE", o => { });
        Prepares("01", "new version, ZIP", o => o.Zipped(_zip));
        var again = new Offer();
        Row("02", "first look", again, SignedRefusal.None);
        Row("02", "the same bytes again, no network", again, SignedRefusal.None);
        again.Now.UtcNow = Until;
        Row("02", "the same bytes after the end", again, SignedRefusal.Time);

        Stops("05", "product", SignedRefusal.Identity, o => o.Change("product=Vitals PC", "product=Vitals"));
        Stops("05", "channel", SignedRefusal.Identity, o => o.Change("channel=beta", "channel=stable"));
        Stops("05", "architecture", SignedRefusal.Identity, o => o.Change("arch=x64", "arch=arm64"));
        Stops("05", "other case", SignedRefusal.Identity, o => o.Change("product=Vitals PC", "product=vitals pc"));
        Stops("06", "offered tag", SignedRefusal.Tag, o => o.Tag = "v0.9.3");
        Stops("06", "offered tag in another case", SignedRefusal.Tag, o => o.Tag = "V0.9.2");
        Stops("06", "no offered tag", SignedRefusal.Tag, o => o.Tag = null);
        Stops("06", "signed tag", SignedRefusal.Tag, o => { o.Change("tag=v0.9.2", "tag=v0.9.3").Change(ZipName, "Vitals-PC-v0.9.3.zip"); o.Tag = "v0.9.3"; });

        // The unsigned check still calls another build of the same version newer; a signed release may not.
        _rows.Add(new KeyValuePair<bool, string>(UpdateChecker.IsNewerVersion("0.9.1", "git-111111111111", "v0.9.1-git-222222222222"), "10 the unsigned check is as before"));
        Stops("10", "same version", SignedRefusal.Version, o => Version(o, "0.9.1"));
        Stops("10", "same version, offered with a git suffix", SignedRefusal.Tag, o => { Version(o, "0.9.1"); o.Tag = "v0.9.1-git-222222222222"; });
        Stops("10", "same version, git suffix signed", SignedRefusal.Tag, o => { Version(o, "0.9.1"); o.Change("tag=v0.9.1", "tag=v0.9.1-git-222222222222").Change("PC-v0.9.1.zip", "PC-v0.9.1-git-222222222222.zip"); o.Tag = "v0.9.1-git-222222222222"; });
        Stops("11", "older version", SignedRefusal.Version, o => Version(o, "0.9.0"));
        Stops("11", "installed version unknown", SignedRefusal.Version, o => o.Now.InstalledVersion = "");
        Stops("12", "sequence 41", SignedRefusal.Sequence, o => o.Change("sequence=42", "sequence=41"));
        Stops("12", "sequence 40", SignedRefusal.Sequence, o => o.Change("sequence=42", "sequence=40"));
        Stops("12", "approved sequence unknown", SignedRefusal.Sequence, o => o.Now.ApprovedSequence = null);
        Stops("12", "approved sequence negative", SignedRefusal.Sequence, o => o.Now.ApprovedSequence = -1);
        Prepares("13", "0.10.0 with 43", o => { Version(o, "0.10.0"); o.Change("sequence=42", "sequence=43"); });

        Prepares("14", "one tick before the end", o => o.Now.UtcNow = Until.AddTicks(-1));
        Stops("14", "at the end", SignedRefusal.Time, o => o.Now.UtcNow = Until);
        Stops("14", "after the end", SignedRefusal.Time, o => o.Now.UtcNow = Until.AddDays(1));
        Prepares("15", "at the start", o => o.Now.UtcNow = From);
        Stops("15", "before the start", SignedRefusal.Time, o => o.Now.UtcNow = From.AddTicks(-1));
        Stops("15", "no trusted clock", SignedRefusal.Time, o => o.Now.UtcNow = null);
        Stops("15", "a local time", SignedRefusal.Time, o => o.Now.UtcNow = DateTime.SpecifyKind(From.AddDays(1), DateTimeKind.Local));
        Stops("19", "an update is pending", SignedRefusal.Pending, o => o.Now.UpdatePending = true);
    }

    static void Version(Offer o, string version)
    {
        o.Text = o.Text.Replace("0.9.2", version);
        o.Tag = "v" + version;
    }

    static void Signatures()
    {
        Stops("03", "no signature", SignedRefusal.Signature, o => o.Signature = new byte[0]);
        Stops("03", "no manifest", SignedRefusal.Signature, o => { o.Raw = new byte[0]; });
        Stops("04", "unknown key", SignedRefusal.Signature, o => { o.Text = Manifest(_foreign, _exe, _zip); o.Signer = _foreign; });
        Stops("04", "unknown key under a known name", SignedRefusal.Signature, o => o.Signer = _foreign);
        Stops("04", "no trusted key", SignedRefusal.Signature, o => o.Trusted = new RSAParameters[0]);
        Stops("04", "short signature", SignedRefusal.Signature, o => o.Signature = Sign(_key, Raw(o.Text)).Take(255).ToArray());
        Stops("04", "long signature", SignedRefusal.Signature, o => o.Signature = Sign(_key, Raw(o.Text)).Concat(new byte[1]).ToArray());
        Stops("04", "SHA-1 signature", SignedRefusal.Signature, o => o.Signature = _key.SignData(Raw(o.Text), "SHA1"));
        Stops("04", "names another trusted key", SignedRefusal.Signature, o =>
        {
            o.Trusted = new[] { _foreign.ExportParameters(false), _key.ExportParameters(false) };
            o.Text = Manifest(_foreign, _exe, _zip);
        });
        Prepares("04", "second trusted key", o => o.Trusted = new[] { _foreign.ExportParameters(false), _key.ExportParameters(false) });
        using (RSACryptoServiceProvider weak = NewKey(1024))
            Stops("04", "1024-bit key", SignedRefusal.Signature, o =>
            {
                o.Trusted = new[] { weak.ExportParameters(false) };
                o.Text = Manifest(weak, _exe, _zip);
                o.Signer = weak;
            });

        // Every single byte of the manifest and of the signature counts.
        byte[] manifest = Raw(new Offer().Text), signature = Sign(_key, manifest);
        int accepted = 0;
        for (int i = 0; i < manifest.Length; i++) { manifest[i] ^= 1; accepted += Accepted(manifest, signature); manifest[i] ^= 1; }
        for (int i = 0; i < signature.Length; i++) { signature[i] ^= 1; accepted += Accepted(manifest, signature); signature[i] ^= 1; }
        _rows.Add(new KeyValuePair<bool, string>(accepted == 0, "04 each of " + (manifest.Length + signature.Length) + " bytes changed: " + accepted + " accepted"));
    }

    static int Accepted(byte[] manifest, byte[] signature)
    {
        return new Offer { Raw = manifest, Signature = signature }.Decide().Refusal == SignedRefusal.Signature ? 0 : 1;
    }

    static void Files()
    {
        byte[] other = (byte[])_exe.Clone();
        other[100000] ^= 1;
        Stops("07", "another EXE of the same length", SignedRefusal.File, o => o.File = other);
        Stops("07", "a shorter EXE", SignedRefusal.File, o => o.File = _exe.Take(_exe.Length - 1).ToArray());
        Stops("07", "a longer EXE", SignedRefusal.File, o => o.File = _exe.Concat(new byte[1]).ToArray());
        Stops("07", "signed length differs", SignedRefusal.File, o => o.Change("Vitals.exe 210000 ", "Vitals.exe 210001 "));
        Stops("07", "no EXE", SignedRefusal.File, o => o.File = null);
        Stops("07", "a file with another name", SignedRefusal.File, o => o.Name = "vitals.exe");
        Stops("07", "the ZIP under the name of the EXE", SignedRefusal.File, o => o.File = _zip);

        byte[] changed = (byte[])_zip.Clone();
        changed[changed.Length / 2] ^= 1;
        Stops("08", "another ZIP of the same length", SignedRefusal.File, o => { o.Zipped(_zip); o.File = changed; });
        Stops("08", "a longer ZIP", SignedRefusal.File, o => { o.Zipped(_zip); o.File = _zip.Concat(new byte[1]).ToArray(); });
        Stops("08", "signed ZIP length differs", SignedRefusal.File, o => o.Zipped(_zip).Change(ZipName + " " + _zip.Length, ZipName + " " + (_zip.Length + 1)));
        Stops("08", "the EXE under the name of the ZIP", SignedRefusal.File, o => { o.Zipped(_zip); o.File = _exe; });
        // From here on the ZIP itself is the signed one.
        Stops("08", "another EXE inside", SignedRefusal.File, o => o.Zipped(Zip("Vitals.exe", other)));
        Stops("08", "a shorter EXE inside", SignedRefusal.File, o => o.Zipped(Zip("Vitals.exe", _exe.Take(1000).ToArray())));
        Stops("08", "a longer EXE inside", SignedRefusal.File, o => o.Zipped(Zip("Vitals.exe", _exe.Concat(new byte[1]).ToArray())));
        Stops("08", "a second file", SignedRefusal.File, o => o.Zipped(Zip("Vitals.exe", _exe, "readme.txt", new byte[1])));
        Stops("08", "the EXE twice", SignedRefusal.File, o => o.Zipped(Zip("Vitals.exe", _exe, "Vitals.exe", _exe)));
        Stops("08", "the EXE in a folder", SignedRefusal.File, o => o.Zipped(Zip("x/Vitals.exe", _exe)));
        Stops("08", "the EXE under another name", SignedRefusal.File, o => o.Zipped(Zip("vitals.exe", _exe)));
        Stops("08", "an empty ZIP", SignedRefusal.File, o => o.Zipped(Zip()));
        Stops("08", "no ZIP at all", SignedRefusal.File, o => o.Zipped(Bytes(5000, 2)));
        Stops("08", "a cut ZIP", SignedRefusal.File, o => o.Zipped(_zip.Take(_zip.Length - 30).ToArray()));
    }

    static void Format()
    {
        string[] lines = new Offer().Text.TrimEnd('\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int n = i;
            string field = lines[i].Split('=')[0];
            Stops("09", "without " + field, SignedRefusal.Format, o => o.Text = Join(lines.Where((l, k) => k != n)));
            Stops("09", "twice " + field, SignedRefusal.Format, o => o.Text = Join(lines.Take(n + 1).Concat(lines.Skip(n))));
            if (i > 0) Stops("09", "empty " + field, SignedRefusal.Format, o => o.Text = Join(lines.Select((l, k) => k == n ? field + "=" : l)));
            if (i > 0) Stops("09", "order of " + field, SignedRefusal.Format, o => o.Text = Join(lines.Take(n - 1).Concat(new[] { lines[n], lines[n - 1] }).Concat(lines.Skip(n + 1))));
        }
        Stops("09", "an extra field", SignedRefusal.Format, o => o.Text += "note=x\n");
        Stops("09", "a third file", SignedRefusal.Format, o => o.Text += "zip=x.zip 1 " + new string('0', 64) + "\n");
        Stops("09", "an extra empty line", SignedRefusal.Format, o => o.Text += "\n");
        Stops("09", "no last line end", SignedRefusal.Format, o => o.Text = o.Text.TrimEnd('\n'));
        Stops("09", "Windows line ends", SignedRefusal.Format, o => o.Text = o.Text.Replace("\n", "\r\n"));
        Stops("09", "a byte order mark", SignedRefusal.Format, o => o.Raw = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Raw(o.Text)).ToArray());
        Stops("09", "a zero byte", SignedRefusal.Format, o => o.Change("channel=beta", "channel=beta\0"));
        Stops("09", "a letter outside ASCII", SignedRefusal.Format, o => o.Change("channel=beta", "channel=b\u00EAta"));
        Stops("09", "another format version", SignedRefusal.Format, o => o.Change("vitals-release 1", "vitals-release 2"));
        Stops("09", "a two-part version", SignedRefusal.Format, o => o.Change("version=0.9.2", "version=0.9"));
        Stops("09", "a leading zero in the version", SignedRefusal.Format, o => o.Change("version=0.9.2", "version=0.09.2"));
        Stops("09", "a leading zero in the sequence", SignedRefusal.Format, o => o.Change("sequence=42", "sequence=042"));
        Stops("09", "a negative sequence", SignedRefusal.Format, o => o.Change("sequence=42", "sequence=-42"));
        Stops("09", "a sequence beyond 64 bits", SignedRefusal.Format, o => o.Change("sequence=42", "sequence=99999999999999999999"));
        Stops("09", "a day that does not exist", SignedRefusal.Format, o => o.Change("2026-02-10T", "2026-02-30T"));
        Stops("09", "a time without its zone", SignedRefusal.Format, o => o.Change("not-after=2026-02-10T12:00:00Z", "not-after=2026-02-10T12:00:00"));
        Stops("09", "an end before the start", SignedRefusal.Format, o => o.Change("not-after=2026-02-10", "not-after=2026-01-01"));
        Stops("09", "a checksum in capitals", SignedRefusal.Format, o => o.Change(Sha(_exe), Sha(_exe).ToUpperInvariant()));
        Stops("09", "a short checksum", SignedRefusal.Format, o => o.Change(Sha(_zip), Sha(_zip).Substring(1)));
        Stops("09", "a file of zero bytes", SignedRefusal.Format, o => o.Change("Vitals.exe 210000", "Vitals.exe 0"));
        Stops("09", "another EXE name", SignedRefusal.Format, o => o.Change("exe=Vitals.exe", "exe=Setup.exe"));
        Stops("09", "the ZIP of another version", SignedRefusal.Tag, o => o.Change("zip=" + ZipName, "zip=Vitals-PC-v0.9.3.zip"));
        Stops("09", "two spaces", SignedRefusal.Format, o => o.Change("exe=Vitals.exe ", "exe=Vitals.exe  "));
        Stops("09", "more than 1024 bytes", SignedRefusal.Format, o => o.Change("product=Vitals PC", "product=" + new string('x', 1024)));
    }

    /// <summary>A fixed sample, signed once with a key that no longer exists: the format may not change unnoticed.</summary>
    static void Sample()
    {
        const string manifest =
            "vitals-release 1\n" +
            "product=Vitals PC\n" +
            "channel=beta\n" +
            "arch=x64\n" +
            "version=0.9.2\n" +
            "tag=v0.9.2\n" +
            "sequence=42\n" +
            "not-before=2026-01-10T12:00:00Z\n" +
            "not-after=2026-02-10T12:00:00Z\n" +
            "key=7dbf0df1a7d3aa9ee726db73850a2e6fd66d2a0aae597a519e47f4e492c198ee\n" +
            "exe=Vitals.exe 38 f3dc66712b1d6550395a2081586e16c79041ac6984e80cc43c2524ed64928055\n" +
            "zip=Vitals-PC-v0.9.2.zip 1 0000000000000000000000000000000000000000000000000000000000000000\n";
        const string modulus = "uW24BXQx0sD8hwVQ6gEaHUr2F9loX3+Bg/7wR29OAK+xWD6HkqwCtYedzPbE0fNmBJb3omI8TtmLo5HOcCMLeQt0g7IjfyS5phTJ88xXN+Ku6qhCkw4BrH7lhJ4Smp5oArQZB8OeJ2TzRfupJXDeiCO36rE4svbLzyEQRKiHLGzrYuEO6ku03vgMOAhjr10hmvtmlv6nL1cynZbC+0R4N2b5YgBXvS4jtvnAkK3mVg7j5ums3CtmEr4w17jlzZ4G3fwaZ61Gwzg0XmrZrtYofb75wK18A6mcVHmx95S+WWVm5chFjSEw8wXUQe3xtDdn4Akzd1v8kJQ+MfHNaPILVQ==";
        const string signature = "N+fyeI1GeacKZ5LSrE0V/VOJeebZHMOIFULr6Lt7Nh9ji9PKn+wvhomJsABaKmnctNoSg+Q1SNX+24E6YCleEM4lMGtgCG8LhQi+ngyEu+aroXtNoZjqC9a5dbwvMBwV928pIOl7tMwRKdHMTaUwSzqV7ZQH5iZkRMb8t2XZqxMUgWoXOpWpGBgC/BRaCTWNTLkCnU9POegF7kFCuN3VXOo400spnbA4tb1MbMi3wj15VcD2FlP3fdgMJ6ounnK20Tt3yaa2qDL9vbYKAwpZW3Wdwj5eV1Aji8BtHP1vHFK0+QfYNINH5MpKAAhRBQcS72fIIxL4fPoU+9eQxR7HVw==";
        var o = new Offer
        {
            Text = manifest, Signature = Convert.FromBase64String(signature), File = Raw("Vitals PC test sample, not a program.\n"),
            Trusted = new[] { new RSAParameters { Modulus = Convert.FromBase64String(modulus), Exponent = Convert.FromBase64String("AQAB") } }
        };
        SignedRelease r = o.Decide();
        _rows.Add(new KeyValuePair<bool, string>(r.Refusal == SignedRefusal.None && r.Sequence == 42 && r.Version == new Version(0, 9, 2), "01 fixed sample: " + r.Refusal));
        o.Text = manifest.Replace("sequence=42", "sequence=43");
        r = o.Decide();
        _rows.Add(new KeyValuePair<bool, string>(r.Refusal == SignedRefusal.Signature, "04 fixed sample with another sequence: " + r.Refusal));
    }

    static string Join(IEnumerable<string> lines) { return string.Concat(lines.Select(l => l + "\n")); }
}
