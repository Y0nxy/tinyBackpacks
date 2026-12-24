using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace tinyBackpacks
{
    [BepInAutoPlugin]
    public partial class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log { get; private set; } = null!;

        private void Awake()
        {
            Log = Logger;

            GameObject runner = new GameObject("TinyBackpacks");
            Object.DontDestroyOnLoad(runner);
            runner.AddComponent<NestedBackpackUI>();

            Log.LogInfo($"Plugin {Name} is loaded!");
        }
    }
}