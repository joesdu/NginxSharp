using System.Diagnostics;
using NginxSharp.Server.Util;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class CipherListTests
{
    private static readonly string[] Rules =
    [
        "HIGH:!aNULL:!MD5",
        "ECDHE-ECDSA-AES128-GCM-SHA256:ECDHE-RSA-AES128-GCM-SHA256:ECDHE-ECDSA-AES256-GCM-SHA384:ECDHE-RSA-AES256-GCM-SHA384:ECDHE-ECDSA-CHACHA20-POLY1305:ECDHE-RSA-CHACHA20-POLY1305:DHE-RSA-AES128-GCM-SHA256:DHE-RSA-AES256-GCM-SHA384:DHE-RSA-CHACHA20-POLY1305",
        "DEFAULT",
        "DEFAULT:!RSA:!PSK",
        "ALL",
        "ALL:COMPLEMENTOFALL",
        "COMPLEMENTOFDEFAULT",
        "ECDHE+AESGCM:ECDHE+CHACHA20",
        "EECDH+AESGCM:EDH+AESGCM",
        "HIGH:!aNULL:!MD5:!kRSA:@STRENGTH",
        "AES:+AES128:-SHA",
        "kEECDH+ECDSA+AES128:kEECDH+ECDSA:kEECDH:-RSA",
        "ECDHE:!CBC:+AESCCM",
        "TLSv1.2+AES",
        "TLSv1+ECDHE",
        "ECDH:ADH:-aNULL",
        "HIGH:MEDIUM:!PSK:!SRP",
        "CAMELLIA:ARIA:@STRENGTH",
        "RSA:!AESCCM8",
        "AES256-SHA:AES128-SHA",
        "TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256:ECDHE-RSA-AES256-SHA384",
        "AESGCM+ECDSA:AESGCM:!PSK BOGUS,SHA256;CHACHA20",
        "HIGH:-ECDHE:ECDHE+AES256:ECDHE",
        "ALL:!ECDHE:+DHE:!SHA1",
    ];

    [TestMethod]
    public void MatchesOpenSslOrdering()
    {
        string? openssl = FindOpenSsl();
        if (openssl is null)
        {
            Assert.Inconclusive("openssl executable not found; set NGINXSHARP_OPENSSL to run the differential test");
            return;
        }

        HashSet<string> known = [.. Run(openssl, "ALL:COMPLEMENTOFALL")];
        foreach (string rule in Rules)
        {
            string[] expected = [.. Run(openssl, rule).Where(n => OpenSslCipherList.Table.Any(c => c.Name == n))];
            string[] actual = [.. OpenSslCipherList.Evaluate(rule).Ciphers.Select(c => c.Name).Where(known.Contains)];
            CollectionAssert.AreEqual(expected, actual, $"cipher string \"{rule}\":\nexpected {string.Join(':', expected)}\nactual   {string.Join(':', actual)}");
        }
    }

    [TestMethod]
    public void RejectsInvalidAndEmptyLists()
    {
        _ = Assert.ThrowsExactly<FormatException>(() => OpenSslCipherList.Evaluate("HIGH:#"));
        _ = Assert.ThrowsExactly<FormatException>(() => OpenSslCipherList.Evaluate("NOTHING"));
        _ = Assert.ThrowsExactly<FormatException>(() => OpenSslCipherList.Evaluate("HIGH:!HIGH"));
        _ = Assert.ThrowsExactly<FormatException>(() => OpenSslCipherList.Evaluate("HIGH:@NOPE"));
        Assert.AreEqual("BOGUS", OpenSslCipherList.Evaluate("HIGH:BOGUS").UnknownTerms.Single());
    }

    [TestMethod]
    public void SecurityLevelRemovesWeakAndNonForwardSecretSuites()
    {
        OpenSslCipherList.Result result = OpenSslCipherList.Evaluate("ALL:@SECLEVEL=3");
        Assert.AreEqual(3, result.SecurityLevel);
        Assert.IsTrue(result.Ciphers.Any(c => c.Name == "AES128-GCM-SHA256"));
        Assert.IsFalse(result.Permitted.Any(c => c.Name == "AES128-GCM-SHA256"));
        Assert.IsTrue(result.Permitted.Any(c => c.Name == "ECDHE-RSA-AES128-GCM-SHA256"));
    }

    private static string[] Run(string openssl, string rule)
    {
        var info = new ProcessStartInfo(openssl) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("ciphers");
        info.ArgumentList.Add(rule);
        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output.Trim().Split(':', StringSplitOptions.RemoveEmptyEntries) : [];
    }

    private static string? FindOpenSsl()
    {
        if (Environment.GetEnvironmentVariable("NGINXSHARP_OPENSSL") is { Length: > 0 } configured && File.Exists(configured))
        {
            return configured;
        }

        string exe = OperatingSystem.IsWindows() ? "openssl.exe" : "openssl";
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(dir, exe)))
            {
                return Path.Combine(dir, exe);
            }

            // Git for Windows ships OpenSSL next to its cmd directory.
            string git = Path.Combine(dir, "..", "usr", "bin", exe);
            if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(dir, "git.exe")) && File.Exists(git))
            {
                return Path.GetFullPath(git);
            }
        }

        return null;
    }
}
