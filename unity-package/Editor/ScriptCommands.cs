using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace UnityLocalMcp
{
    static class ScriptCommands
    {
        const long MaxReadBytes = 2 * 1024 * 1024;
        const string BackupFolder = "Library/UnityLocalMcp/Backups";

        static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".shader", ".hlsl", ".cginc", ".compute", ".json", ".txt", ".md", ".xml", ".yaml", ".yml",
            ".csv", ".asmdef", ".asmref", ".uss", ".uxml", ".inputactions",
        };

        /// <summary>When a script was just written, when Unity can be expected to report its state.</summary>
        static double s_SettleUntil;

        public static bool RefreshPending => Deferred.Pending > 0 || EditorApplication.timeSinceStartup < s_SettleUntil;

        public static JToken ListAssets(Args args)
        {
            var folder = args.Text("folder").Replace('\\', '/').TrimEnd('/');
            if (folder.Length == 0) folder = "Assets";
            if (!AssetDatabase.IsValidFolder(folder)) throw new CommandException($"No folder '{folder}'.");

            var type = args.Text("type");
            var limit = args.Int("limit", 50, 1, 200);
            var filter = args.Text("query") + (type.Length > 0 ? " t:" + type : "");

            var paths = AssetDatabase.FindAssets(filter, new[] { folder })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => !AssetDatabase.IsValidFolder(p))
                .Distinct()
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (paths.Count == 0) return "No matching assets.";
            var header = paths.Count > limit ? $"Found {paths.Count}, showing {limit}:" : $"Found {paths.Count}:";
            return header + "\n" + string.Join("\n", paths.Take(limit));
        }

        public static JToken ReadScript(Args args)
        {
            var path = ProjectPaths.Normalise(args.Required("path"));
            var full = ProjectPaths.ForReading(path);
            if (!TextExtensions.Contains(Path.GetExtension(path)))
            {
                throw new CommandException("Only text files such as .cs, .shader or .json can be read.");
            }

            if (!File.Exists(full))
            {
                throw new CommandException($"No file '{path}'. Use list_assets to find it.");
            }

            if (new FileInfo(full).Length > MaxReadBytes) throw new CommandException("That file is too large to read.");

            var lines = File.ReadAllLines(full);
            if (lines.Length == 0) return $"{path} is empty.";

            var start = args.Int("start_line", 1, 1, lines.Length);
            var count = args.Int("max_lines", 200, 1, 1000);
            var shown = lines.Skip(start - 1).Take(count).ToList();
            return $"{path} (lines {start}-{start + shown.Count - 1} of {lines.Length})\n" + string.Join("\n", shown);
        }

        public static JToken WriteScript(Args args)
        {
            if (!BridgeSettings.AllowScriptWrites)
            {
                throw new CommandException("The user turned off script writing (Window > Unity Local MCP).");
            }

            var path = ProjectPaths.Normalise(args.Required("path"));
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                throw new CommandException("Only C# files ending in .cs can be written.");
            }

            var full = ProjectPaths.InAssets(path);
            var contents = args.Raw("contents");
            if (contents.Trim().Length == 0) throw new CommandException("'contents' is empty. Send the whole file.");

            var result = new JObject { ["written"] = path };
            if (File.Exists(full))
            {
                if (args.OptionalBool("overwrite") != true)
                {
                    throw new CommandException(
                        $"'{path}' already exists. Read it with read_script, then call again with overwrite=true.");
                }

                result["previousVersion"] = Backup(full);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, contents, new UTF8Encoding(false));

            var className = Path.GetFileNameWithoutExtension(path);
            if (contents.Contains("MonoBehaviour") &&
                !Regex.IsMatch(contents, $@"\bclass\s+{Regex.Escape(className)}\b"))
            {
                result["warning"] = $"Unity needs a class named {className} in {className}.cs to attach it to objects.";
            }

            // Refresh after the reply has left, because compiling reloads the bridge.
            Deferred.Run(() =>
            {
                s_SettleUntil = EditorApplication.timeSinceStartup + 1.5;
                AssetDatabase.Refresh();
            });

            result["next"] = "Unity is compiling. Call get_console_logs with level=error to check it.";
            return result;
        }

        /// <summary>Copies a file aside before it is replaced and returns where it went.</summary>
        public static string Backup(string full)
        {
            var folder = Path.Combine(ProjectInfo.Root, BackupFolder);
            Directory.CreateDirectory(folder);
            var name = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{Path.GetFileName(full)}";
            File.Copy(full, Path.Combine(folder, name), true);
            return BackupFolder + "/" + name;
        }
    }
}
