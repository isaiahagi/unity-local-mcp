using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace UnityLocalMcp
{
    /// <summary>A failure whose message is meant for the model that sent the command.</summary>
    public sealed class CommandException : Exception
    {
        public CommandException(string message) : base(message) { }
    }

    static class CommandRouter
    {
        readonly struct Command
        {
            public Command(Func<Args, JToken> run, bool writes)
            {
                Run = run;
                Writes = writes;
            }

            public Func<Args, JToken> Run { get; }
            public bool Writes { get; }
        }

        static Command Read(Func<Args, JToken> run) => new Command(run, false);

        static Command Write(Func<Args, JToken> run) => new Command(run, true);

        static readonly Dictionary<string, Command> Commands = new Dictionary<string, Command>
        {
            { "get_editor_state", Read(InspectCommands.GetEditorState) },
            { "get_hierarchy", Read(InspectCommands.GetHierarchy) },
            { "find_objects", Read(InspectCommands.FindObjects) },
            { "get_object", Read(InspectCommands.GetObject) },
            { "create_object", Write(EditCommands.CreateObject) },
            { "update_object", Write(EditCommands.UpdateObject) },
            { "delete_object", Write(EditCommands.DeleteObject) },
            { "add_component", Write(EditCommands.AddComponent) },
            { "remove_component", Write(EditCommands.RemoveComponent) },
            { "set_property", Write(EditCommands.SetProperty) },
            { "set_color", Write(EditCommands.SetColor) },
            { "create_prefab", Write(EditCommands.CreatePrefab) },
            { "list_assets", Read(ScriptCommands.ListAssets) },
            { "read_script", Read(ScriptCommands.ReadScript) },
            { "write_script", Write(ScriptCommands.WriteScript) },
            { "get_console_logs", Read(EditorCommands.GetConsoleLogs) },
            { "set_play_mode", Write(EditorCommands.SetPlayMode) },
            { "save_scene", Write(EditorCommands.SaveScene) },
        };

        public static JToken Execute(string name, JObject parameters)
        {
            if (!Commands.TryGetValue(name, out var command))
            {
                throw new CommandException(
                    $"Unknown command '{name}'. Update the Unity package and the Python server to the same version.");
            }

            var args = new Args(parameters);
            if (!command.Writes) return command.Run(args);

            if (BridgeSettings.ReadOnly)
            {
                throw new CommandException(
                    "The user put the Unity bridge in read-only mode (Window > Unity Local MCP).");
            }

            // One command is one undo step, and a failed command leaves nothing half done.
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("MCP " + name);
            try
            {
                var result = command.Run(args);
                Undo.CollapseUndoOperations(group);
                return result;
            }
            catch
            {
                Undo.RevertAllDownToGroup(group);
                throw;
            }
        }
    }

    sealed class Args
    {
        readonly JObject _values;

        public Args(JObject values) => _values = values;

        /// <summary>The value exactly as sent, or an empty string.</summary>
        public string Raw(string key)
        {
            var token = _values[key];
            return token == null || token.Type == JTokenType.Null ? "" : token.ToString();
        }

        public string Text(string key) => Raw(key).Trim();

        public string Required(string key)
        {
            var value = Text(key);
            if (value.Length == 0) throw new CommandException($"'{key}' is required.");
            return value;
        }

        public int Int(string key, int fallback, int min, int max)
        {
            return int.TryParse(Text(key), out var value) ? Math.Min(Math.Max(value, min), max) : fallback;
        }

        public bool? OptionalBool(string key)
        {
            var value = Text(key);
            if (value.Length == 0) return null;
            if (bool.TryParse(value, out var parsed)) return parsed;
            throw new CommandException($"'{key}' must be true or false.");
        }
    }
}
