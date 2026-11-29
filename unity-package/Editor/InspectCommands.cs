using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityLocalMcp
{
    static class InspectCommands
    {
        public static JToken GetEditorState(Args args)
        {
            var scene = SceneManager.GetActiveScene();
            var state = new JObject
            {
                ["project"] = ProjectInfo.Name,
                ["unity"] = Application.unityVersion,
                ["scene"] = string.IsNullOrEmpty(scene.path) ? "(new scene, never saved)" : scene.path,
                ["unsavedChanges"] = scene.isDirty,
                ["playMode"] = !EditorApplication.isPlaying ? "stopped"
                    : EditorApplication.isPaused ? "paused"
                    : "playing",
                ["compiling"] = EditorApplication.isCompiling,
                ["scriptErrors"] = EditorUtility.scriptCompilationFailed,
                ["selected"] = new JArray(Selection.gameObjects
                    .Where(o => o.scene.IsValid())
                    .Take(10)
                    .Select(o => (object)SceneObjects.PathOf(o))
                    .ToArray()),
            };

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null) state["editingPrefab"] = stage.assetPath;
            if (BridgeSettings.ReadOnly) state["readOnly"] = true;
            return state;
        }

        public static JToken GetHierarchy(Args args)
        {
            var parent = args.Text("parent").Trim('/');
            var depth = args.Int("depth", 3, 1, 20);
            var limit = args.Int("limit", 100, 1, 500);

            var output = new StringBuilder();
            List<Transform> start;
            if (parent.Length > 0)
            {
                var root = SceneObjects.Resolve(parent, "parent");
                start = SceneObjects.Children(root.transform);
                output.Append("Children of ").Append(SceneObjects.PathOf(root)).Append(":\n");
            }
            else
            {
                start = SceneObjects.Roots();
                var scene = SceneManager.GetActiveScene();
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                output.Append(stage != null
                    ? $"Prefab: {stage.assetPath}\n"
                    : $"Scene: {(string.IsNullOrEmpty(scene.name) ? "(new scene)" : scene.name)}\n");
            }

            if (start.Count == 0) return output.Append("(no objects)").ToString();

            var shown = 0;
            var cutOff = false;

            void Visit(IReadOnlyList<Transform> siblings, int level)
            {
                foreach (var (transform, label) in SceneObjects.Labelled(siblings))
                {
                    if (shown >= limit)
                    {
                        cutOff = true;
                        return;
                    }

                    shown++;
                    var children = SceneObjects.Children(transform);
                    output.Append(' ', (level - 1) * 2).Append(label).Append(Summary(transform.gameObject));
                    if (children.Count > 0 && level >= depth) output.Append(" (+").Append(children.Count).Append(" children)");
                    output.Append('\n');
                    if (level < depth) Visit(children, level + 1);
                }
            }

            Visit(start, 1);
            if (cutOff) output.Append($"(stopped at {limit} objects; set parent or raise limit)");
            return output.ToString().TrimEnd();
        }

        static string Summary(GameObject gameObject)
        {
            var components = gameObject.GetComponents<Component>()
                .Where(c => !(c is Transform))
                .Select(c => c == null ? "MissingScript" : c.GetType().Name)
                .ToList();
            var summary = components.Count > 0 ? $"  [{string.Join(", ", components)}]" : "";
            return gameObject.activeSelf ? summary : summary + " (inactive)";
        }

        public static JToken FindObjects(Args args)
        {
            var name = args.Text("name");
            var component = args.Text("component");
            var tag = args.Text("tag");
            var limit = args.Int("limit", 50, 1, 200);

            var type = component.Length > 0 ? ComponentTypes.Resolve(component) : null;
            if (tag.Length > 0) RequireTag(tag);

            var matches = SceneObjects.Walk().Where(node =>
                    (name.Length == 0 || node.Transform.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) &&
                    (type == null || node.Transform.GetComponent(type) != null) &&
                    (tag.Length == 0 || node.Transform.gameObject.tag == tag))
                .ToList();

            if (matches.Count == 0) return "No matching objects.";

            var lines = matches.Take(limit).Select(n => n.Path + Summary(n.Transform.gameObject));
            var header = matches.Count > limit ? $"Found {matches.Count}, showing {limit}:" : $"Found {matches.Count}:";
            return header + "\n" + string.Join("\n", lines);
        }

        public static void RequireTag(string tag)
        {
            if (InternalEditorUtility.tags.Contains(tag)) return;
            throw new CommandException(
                $"No tag '{tag}'. Existing tags: {string.Join(", ", InternalEditorUtility.tags)}");
        }

        public static JToken GetObject(Args args)
        {
            var gameObject = SceneObjects.Resolve(args.Required("target"));
            var path = SceneObjects.PathOf(gameObject);
            var componentName = args.Text("component");

            if (componentName.Length > 0)
            {
                var component = ComponentTypes.Find(gameObject, componentName);
                return new JObject
                {
                    ["path"] = path,
                    ["component"] = component.GetType().Name,
                    ["properties"] = SerializedValues.ReadAll(component),
                };
            }

            var transform = gameObject.transform;
            var result = new JObject
            {
                ["path"] = path,
                ["active"] = gameObject.activeSelf,
                ["tag"] = gameObject.tag,
                ["layer"] = LayerMask.LayerToName(gameObject.layer),
                ["position"] = Values.Format(transform.localPosition),
                ["rotation"] = Values.Format(transform.localEulerAngles),
                ["scale"] = Values.Format(transform.localScale),
                ["components"] = new JArray(gameObject.GetComponents<Component>()
                    .Select(c => (object)(c == null ? "MissingScript" : c.GetType().Name))
                    .ToArray()),
            };

            if (transform.parent != null) result["worldPosition"] = Values.Format(transform.position);

            var children = SceneObjects.Children(transform);
            if (children.Count > 0)
            {
                result["children"] = new JArray(SceneObjects.Labelled(children)
                    .Take(30)
                    .Select(c => (object)c.label)
                    .ToArray());
                if (children.Count > 30) result["childCount"] = children.Count;
            }

            return result;
        }
    }
}
