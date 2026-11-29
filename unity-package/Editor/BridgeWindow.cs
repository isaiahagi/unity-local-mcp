using UnityEditor;
using UnityEngine;

namespace UnityLocalMcp
{
    public sealed class BridgeWindow : EditorWindow
    {
        const string LmStudioConfig =
            "{\n" +
            "  \"mcpServers\": {\n" +
            "    \"unity\": {\n" +
            "      \"command\": \"uvx\",\n" +
            "      \"args\": [\"--from\", \"git+https://github.com/isaiahagi/unity-local-mcp\", \"unity-local-mcp\"]\n" +
            "    }\n" +
            "  }\n" +
            "}";

        const string OllamaCommand =
            "uvx --from git+https://github.com/isaiahagi/unity-local-mcp unity-local-mcp chat";

        [MenuItem("Window/Unity Local MCP")]
        static void Open()
        {
            var window = GetWindow<BridgeWindow>("Local MCP");
            window.minSize = new Vector2(320, 300);
        }

        void OnInspectorUpdate() => Repaint();

        void OnGUI()
        {
            EditorGUILayout.LabelField("Bridge", EditorStyles.boldLabel);
            if (BridgeServer.IsRunning)
            {
                EditorGUILayout.HelpBox($"Running on 127.0.0.1:{BridgeServer.Port}", MessageType.Info);
                if (GUILayout.Button("Stop")) BridgeServer.StopByUser();
            }
            else
            {
                var message = string.IsNullOrEmpty(BridgeServer.LastError)
                    ? "Stopped"
                    : "Stopped: " + BridgeServer.LastError;
                EditorGUILayout.HelpBox(message, MessageType.Warning);
                if (GUILayout.Button("Start")) BridgeServer.StartByUser();
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Permissions", EditorStyles.boldLabel);
            BridgeSettings.ReadOnly = EditorGUILayout.ToggleLeft(
                new GUIContent("Read-only", "Refuse every command that changes the project."),
                BridgeSettings.ReadOnly);
            using (new EditorGUI.DisabledScope(BridgeSettings.ReadOnly))
            {
                BridgeSettings.AllowScriptWrites = EditorGUILayout.ToggleLeft(
                    new GUIContent("Allow writing scripts", "Scripts you let a model write run inside this editor."),
                    BridgeSettings.AllowScriptWrites);
            }

            BridgeSettings.AutoStart = EditorGUILayout.ToggleLeft(
                new GUIContent("Start with the editor"), BridgeSettings.AutoStart);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Connect a model", EditorStyles.boldLabel);
            if (GUILayout.Button("Copy LM Studio mcp.json")) Copy(LmStudioConfig);
            if (GUILayout.Button("Copy Ollama chat command")) Copy(OllamaCommand);
        }

        void Copy(string text)
        {
            EditorGUIUtility.systemCopyBuffer = text;
            ShowNotification(new GUIContent("Copied"));
        }
    }
}
