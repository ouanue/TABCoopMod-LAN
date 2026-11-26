using System;
using System.IO;
using System.Reflection;

namespace TABCoopMod.Core
{
    /// <summary>
    /// Central version metadata shared across assembly attributes, networking handshakes,
    /// Steam lobby metadata, UI headers, and version-tagged log records.
    /// </summary>
    public static class ModInfo
    {
        // LAN-enabled build, rebased on upstream v0.2.11.
        //
        // The *assembly* version is deliberately kept at 0.1.5.0: the installed
        // TheyAreBillions.exe.config pins "TABCoopMod, Version=0.1.5.0" in appDomainManagerAssembly,
        // so bumping it would require rewriting the game config (and the mod would not load otherwise).
        //
        // Only the advertised version string changes. It is used for the TCP/Steam-P2P handshake and
        // the "tab_coop_ver" lobby metadata, so this LAN build and any upstream build (including
        // upstream v0.2.11) are explicitly rejected instead of silently mismatching protocols.
        public const string Version = "0.2.11-LAN";
        public const string Tag = "v" + Version;
        public const string AssemblyVersion = "0.1.5.0";

        public static string GetBuildTimestamp()
        {
            try
            {
                string loc = typeof(ModInfo).Assembly.Location;
                if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
                    return File.GetLastWriteTime(loc).ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch { }
            return "unknown";
        }
    }
}
