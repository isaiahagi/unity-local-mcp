using System;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace UnityLocalMcp
{
    /// <summary>Runs work on a later editor update, after the current reply has been sent.</summary>
    static class Deferred
    {
        public static int Pending { get; private set; }

        public static void Run(Action action, double delaySeconds = 0.25)
        {
            var due = EditorApplication.timeSinceStartup + delaySeconds;
            Pending++;

            void Tick()
            {
                if (EditorApplication.timeSinceStartup < due) return;
                EditorApplication.update -= Tick;
                Pending--;
                action();
            }

            EditorApplication.update += Tick;
        }
    }

    static class EditorCommands
    {
        public static JToken GetConsoleLogs(Args args)
        {
            var level = args.Text("level").ToLowerInvariant();
            var limit = args.Int("limit", 20, 1, 100);
            return new JObject
            {
                ["compiling"] = EditorApplication.isCompiling || EditorApplication.isUpdating ||
                                ScriptCommands.RefreshPending,
                ["text"] = ConsoleLog.Read(level, limit),
            };
        }

        public static JToken SetPlayMode(Args args)
        {
            var action = args.Required("action").ToLowerInvariant();
            switch (action)
            {
                case "play":
                    if (EditorApplication.isPlaying) return "Unity is already in Play mode.";
                    if (EditorUtility.scriptCompilationFailed)
                    {
                        throw new CommandException(
                            "Play mode is blocked by compile errors. Check get_console_logs with level=error.");
                    }

                    Deferred.Run(() => EditorApplication.isPlaying = true);
                    return "Entering Play mode.";

                case "stop":
                    if (!EditorApplication.isPlaying) return "Unity is not in Play mode.";
                    Deferred.Run(() => EditorApplication.isPlaying = false);
                    return "Leaving Play mode.";

                case "pause":
                case "unpause":
                    if (!EditorApplication.isPlaying) throw new CommandException("Unity is not in Play mode.");
                    EditorApplication.isPaused = action == "pause";
                    return action == "pause" ? "Paused." : "Resumed.";

                default:
                    throw new CommandException("'action' must be play, stop, pause or unpause.");
            }
        }

        public static JToken SaveScene(Args args)
        {
            if (EditorApplication.isPlaying) throw new CommandException("Stop Play mode before saving.");
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
            {
                throw new CommandException("A prefab is open in Prefab Mode. Ask the user to save it in Unity.");
            }

            var scene = SceneManager.GetActiveScene();
            var path = args.Text("path");
            if (path.Length > 0)
            {
                path = ProjectPaths.Normalise(path);
                if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    throw new CommandException("A scene path must end in .unity.");
                }

                var full = ProjectPaths.InAssets(path);
                if (path != scene.path && File.Exists(full))
                {
                    throw new CommandException($"Another scene already exists at '{path}'. Choose a new name.");
                }

                Materials.EnsureFolder(path.Substring(0, path.LastIndexOf('/')));
                if (!EditorSceneManager.SaveScene(scene, path)) throw new CommandException("Unity could not save it.");
                return $"Saved {path}.";
            }

            // Saving a never-saved scene without a path would open a file dialog and block the editor.
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var loaded = SceneManager.GetSceneAt(i);
                if (loaded.isLoaded && string.IsNullOrEmpty(loaded.path))
                {
                    throw new CommandException(
                        "This scene has never been saved. Call save_scene with a path such as Assets/Scenes/Main.unity.");
                }
            }

            if (!EditorSceneManager.SaveOpenScenes()) throw new CommandException("Unity could not save the scene.");
            return $"Saved {scene.path}.";
        }
    }
}
