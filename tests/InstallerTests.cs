using System;
using System.IO;
using System.Security.Cryptography;
using Puls;

internal static class InstallerTests
{
    // No disk replacement, network connection or application launch in this suite.
    internal static int Run()
    {
        int checks = 0;
        Action<bool, string> check = (ok, description) => {
            if (!ok) throw new InvalidOperationException("Installer: " + description);
            checks++;
        };
        check(UpdateInstaller.LocalPath(@"C:\Example\Монитор ПК.exe"), "portable renamed executable");
        foreach (var path in new[] {
            null, "", "Puls.exe", @"..\Puls.exe", @"C:Puls.exe", @"C:\Example\app.dll",
            @"C:\Example\..\Puls.exe", @"C:\Example\Puls.exe:stream.exe", @"\\host\share\Puls.exe",
            @"\\?\C:\Example\Puls.exe", @"\\.\C:\Example\Puls.exe", @"C:\" + new string('x', 210) + ".exe" })
            check(!UpdateInstaller.LocalPath(path), "reject nonlocal or ambiguous name");

        var release = new Version(3, 5, 17);
        check(UpdateInstaller.VersionMatches(release, new Version(3, 5, 17, 0)), "matching file version");
        foreach (var wrong in new[] { null, release, new Version(3, 5, 17, 1),
            new Version(3, 5, 18, 0), new Version(3, 4, 17, 0), new Version(2, 5, 17, 0) })
            check(!UpdateInstaller.VersionMatches(release, wrong), "strict version match");
        check(!UpdateInstaller.VersionMatches(new Version(3, 5, 17, 0), new Version(3, 5, 17, 0)),
            "release must have exactly three components");

        byte[] image = { 0x4D, 0x5A, 0x00, 0x01 };
        string digest;
        using (var sha = SHA256.Create())
            digest = BitConverter.ToString(sha.ComputeHash(image)).Replace("-", "").ToLowerInvariant();
        var unsigned = new ReleaseInfo { Version = release, Tag = "v3.5.17", Digest = digest };
        foreach (var record in new[] { null, new ReleaseInfo(), unsigned })
        {
            bool rejected = false;
            try { using (UpdateInstaller.Stage(record, image)) { } }
            catch (InvalidDataException) { rejected = true; }
            check(rejected, "fail before staging an unverified image, even with a matching digest");
        }
        return checks;
    }
}
