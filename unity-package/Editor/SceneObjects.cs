using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityLocalMcp
{
    /// <summary>
    /// Addresses scene objects by hierarchy path. Siblings that share a name get an index,
    /// as in "Enemies/Orc[1]", which small models read far more reliably than numeric ids.
    /// </summary>
    static class SceneObjects
    {
        public readonly struct Node
        {
            public Node(Transform transform, string path, string plainPath)
            {
                Transform = transform;
                Path = path;
                PlainPath = plainPath;
            }

            public Transform Transform { get; }
            public string Path { get; }
            public string PlainPath { get; }
        }

        public static List<Transform> Roots()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null) return new List<Transform> { stage.prefabContentsRoot.transform };

            var roots = new List<Transform>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                roots.AddRange(scene.GetRootGameObjects().Where(IsVisible).Select(o => o.transform));
            }

            return roots;
        }

        public static List<Transform> Children(Transform parent)
        {
            var children = new List<Transform>(parent.childCount);
            foreach (Transform child in parent)
            {
                if (IsVisible(child.gameObject)) children.Add(child);
            }

            return children;
        }

        static bool IsVisible(GameObject gameObject) => (gameObject.hideFlags & HideFlags.HideInHierarchy) == 0;

        public static IEnumerable<(Transform transform, string label)> Labelled(IReadOnlyList<Transform> siblings)
        {
            var totals = new Dictionary<string, int>();
            foreach (var sibling in siblings)
            {
                totals.TryGetValue(sibling.name, out var count);
                totals[sibling.name] = count + 1;
            }

            var seen = new Dictionary<string, int>();
            foreach (var sibling in siblings)
            {
                var name = sibling.name;
                seen.TryGetValue(name, out var index);
                seen[name] = index + 1;
                yield return (sibling, totals[name] > 1 ? $"{name}[{index}]" : name);
            }
        }

        /// <summary>Every object, parents before children.</summary>
        public static IEnumerable<Node> Walk() => Walk(Roots(), "", "");

        static IEnumerable<Node> Walk(IReadOnlyList<Transform> siblings, string prefix, string plainPrefix)
        {
            foreach (var (transform, label) in Labelled(siblings))
            {
                var node = new Node(transform, prefix + label, plainPrefix + transform.name);
                yield return node;
                foreach (var child in Walk(Children(transform), node.Path + "/", node.PlainPath + "/"))
                {
                    yield return child;
                }
            }
        }

        public static string PathOf(GameObject gameObject)
        {
            var parts = new List<string>();
            for (var current = gameObject.transform; current != null; current = current.parent)
            {
                var siblings = current.parent != null ? Children(current.parent) : Roots();
                var label = Labelled(siblings).FirstOrDefault(s => s.transform == current).label;
                parts.Add(label ?? current.name);

                // In Prefab Mode the prefab root is the top of the visible hierarchy.
                if (current.parent != null && Roots().Contains(current)) break;
            }

            parts.Reverse();
            return string.Join("/", parts);
        }

        public static GameObject Resolve(string target, string argument = "target")
        {
            var wanted = (target ?? "").Trim().Trim('/');
            if (wanted.Length == 0)
            {
                throw new CommandException($"'{argument}' is required: an object path such as 'Parent/Child'.");
            }

            var nodes = Walk().ToList();
            var tests = new Func<Node, bool>[]
            {
                n => n.Path == wanted,
                n => n.PlainPath == wanted,
                n => n.Transform.name == wanted,
                n => n.PlainPath.Equals(wanted, StringComparison.OrdinalIgnoreCase),
                n => n.Transform.name.Equals(wanted, StringComparison.OrdinalIgnoreCase),
            };

            foreach (var test in tests)
            {
                var matches = nodes.Where(test).Take(10).ToList();
                if (matches.Count == 1) return matches[0].Transform.gameObject;
                if (matches.Count > 1)
                {
                    throw new CommandException(
                        $"'{wanted}' matches several objects. Use one of these paths: " +
                        string.Join(", ", matches.Select(m => m.Path)));
                }
            }

            var last = wanted.Substring(wanted.LastIndexOf('/') + 1);
            var similar = nodes
                .Where(n => n.Transform.name.IndexOf(last, StringComparison.OrdinalIgnoreCase) >= 0)
                .Take(5)
                .Select(n => n.Path)
                .ToList();
            var hint = similar.Count > 0
                ? "Similar: " + string.Join(", ", similar)
                : "Use get_hierarchy or find_objects to see what exists.";
            throw new CommandException($"No object '{wanted}' in the open scene. {hint}");
        }
    }
}
