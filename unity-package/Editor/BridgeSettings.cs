using UnityEditor;

namespace UnityLocalMcp
{
    /// <summary>Per-project switches. Stored in EditorPrefs, so they are never committed.</summary>
    public static class BridgeSettings
    {
        public static bool AutoStart
        {
            get => EditorPrefs.GetBool(Key(nameof(AutoStart)), true);
            set => EditorPrefs.SetBool(Key(nameof(AutoStart)), value);
        }

        public static bool ReadOnly
        {
            get => EditorPrefs.GetBool(Key(nameof(ReadOnly)), false);
            set => EditorPrefs.SetBool(Key(nameof(ReadOnly)), value);
        }

        public static bool AllowScriptWrites
        {
            get => EditorPrefs.GetBool(Key(nameof(AllowScriptWrites)), true);
            set => EditorPrefs.SetBool(Key(nameof(AllowScriptWrites)), value);
        }

        static string Key(string name) => $"UnityLocalMcp.{ProjectInfo.Key}.{name}";
    }
}
