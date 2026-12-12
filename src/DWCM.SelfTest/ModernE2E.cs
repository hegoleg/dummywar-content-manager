using System;
using System.IO;
using System.Linq;
using DWCM.Core;

namespace DWCM.SelfTest;

public static class ModernE2E
{
    public static int Run()
    {
        var paths = new AppPaths();
        var services = new AppServices(paths);
        if (services.ModernGame == null)
        {
            Console.Error.WriteLine("0.0.6 not found");
            return 2;
        }
        var zip = @"C:\Users\Egor\AppData\Local\Temp\opencode\battle-tweaks.zip";
        if (!File.Exists(zip))
        {
            Console.Error.WriteLine("Battle Tweaks ZIP not found: " + zip);
            return 2;
        }

        var state = services.ModernState();
        var previousActive = state.Active;
        var packageId = "dwmods.battle-tweaks";
        var target = Path.Combine(paths.ModernModsDir, packageId + ".dwm");
        var already = File.Exists(target);
        if (already)
        {
            Console.Error.WriteLine("Test mod is already installed; refusing to overwrite: " + target);
            return 3;
        }

        try
        {
            var mod = services.InstallArchive(zip, null, previousActive == "Vanilla" ? "Default" : previousActive,
                new Progress<string>(Console.WriteLine), "e2e");
            Console.WriteLine("Installed: " + mod.Title + " -> " + target);
            Console.WriteLine("File exists: " + File.Exists(target));
            var after = services.ModernState();
            var active = after.Active;
            var profile = services.Profiles.Read(active);
            var on = profile.Mods.Any(m => string.Equals(m.Id, packageId, StringComparison.OrdinalIgnoreCase) && m.Enabled);
            Console.WriteLine("Active profile: " + active + ", enabled: " + on);
            if (!on) throw new InvalidOperationException("Mod was not enabled in the active profile");

            services.RemoveMod(mod);
            Console.WriteLine("After remove, file exists: " + File.Exists(target));
            var profile2 = services.Profiles.Read(active);
            Console.WriteLine("After remove, in profile: " + profile2.Mods.Any(m => string.Equals(m.Id, packageId, StringComparison.OrdinalIgnoreCase)));
            return File.Exists(target) ? 4 : 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 5;
        }
    }
}
