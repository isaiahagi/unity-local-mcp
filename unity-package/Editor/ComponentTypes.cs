using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityLocalMcp
{
    static class ComponentTypes
    {
        public static Type Resolve(string name)
        {
            var wanted = (name ?? "").Replace(" ", "");
            var all = TypeCache.GetTypesDerivedFrom<Component>().Where(t => !t.IsGenericTypeDefinition).ToList();

            var byFullName = all.FirstOrDefault(
                t => string.Equals(t.FullName, wanted, StringComparison.OrdinalIgnoreCase));
            if (byFullName != null) return byFullName;

            var matches = all.Where(t => string.Equals(t.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1)
            {
                // Prefer the engine's own type, then a script without a namespace.
                var engine = matches.Where(t => t.Namespace == "UnityEngine").ToList();
                var global = matches.Where(t => t.Namespace == null).ToList();
                if (engine.Count == 1) matches = engine;
                else if (global.Count == 1) matches = global;
            }

            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
            {
                throw new CommandException(
                    $"'{name}' is ambiguous. Use one of: {string.Join(", ", matches.Select(t => t.FullName))}");
            }

            throw new CommandException(
                $"No component type '{name}'. Examples: Rigidbody, BoxCollider, AudioSource, Light, " +
                "or the class name of your own script once it compiles.");
        }

        public static Component Find(GameObject gameObject, string name)
        {
            var wanted = (name ?? "").Replace(" ", "");
            var components = gameObject.GetComponents<Component>().Where(c => c != null).ToList();
            var match = components.FirstOrDefault(c =>
                string.Equals(c.GetType().Name, wanted, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.GetType().FullName, wanted, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;

            throw new CommandException(
                $"'{SceneObjects.PathOf(gameObject)}' has no '{name}' component. It has: " +
                string.Join(", ", components.Select(c => c.GetType().Name)));
        }
    }
}
