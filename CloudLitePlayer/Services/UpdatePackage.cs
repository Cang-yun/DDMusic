using System;
using System.IO;
using System.Security.Cryptography;

// Shared with the standalone .NET Framework updater.
namespace CloudLitePlayer.Services
{
    internal static class UpdatePackage
    {
        internal const string Setup = "DDMusic-Setup-win-x64.exe";
        internal const string Helper = "DDMusic.Update.exe";

        internal static string Digest(Stream input)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }
    }
}
