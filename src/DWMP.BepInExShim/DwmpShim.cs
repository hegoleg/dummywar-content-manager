using System;
using System.IO;
using System.Reflection;
using BepInEx;

namespace DWCM.DwmpShim
{
    /// <summary>
    /// Starts DWMP (DummyWar.Multiplayer) inside a BepInEx 5 profile.
    /// DWMP normally loads through Doorstop; under BepInEx there is only one Doorstop
    /// target, so this tiny plugin calls DWMP's own bootstrap through reflection.
    /// </summary>
    [BepInPlugin("dwcm.dwmp.shim", "DWMP BepInEx Shim", "1.0.0")]
    public sealed class DwmpShim : BaseUnityPlugin
    {
        private void Awake()
        {
            try
            {
                string pluginDir = Path.Combine(Paths.PluginPath, "DWMP");
                string[] candidates =
                {
                    Path.Combine(pluginDir, "DummyWar.Multiplayer.dll"),
                    Path.Combine(Paths.PluginPath, "DummyWar.Multiplayer.dll")
                };
                string dll = null;
                foreach (string candidate in candidates)
                {
                    if (File.Exists(candidate)) { dll = candidate; break; }
                }
                if (dll == null)
                {
                    Logger.LogError("DWMP: DummyWar.Multiplayer.dll not found in BepInEx/plugins/DWMP");
                    return;
                }

                Assembly assembly = Assembly.LoadFrom(dll);
                Type bootstrap = assembly.GetType("DummyWar.Multiplayer.Bootstrap");
                if (bootstrap == null) bootstrap = assembly.GetType("Doorstop.Entrypoint");
                MethodInfo start = bootstrap == null ? null : bootstrap.GetMethod("Start", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (start == null)
                {
                    Logger.LogError("DWMP: entrypoint Start() not found");
                    return;
                }
                start.Invoke(null, null);
                Logger.LogInfo("DWMP started through BepInEx shim");
            }
            catch (Exception ex)
            {
                Logger.LogError("DWMP shim failed: " + ex);
            }
        }
    }
}
