using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityLocalMcp
{
    /// <summary>Coloring objects, using one small material asset per color.</summary>
    static class Materials
    {
        const string Folder = "Assets/UnityLocalMcp/Materials";

        /// <summary>Colors the object and says what was changed.</summary>
        public static string Apply(GameObject gameObject, Color color)
        {
            var light = gameObject.GetComponent<Light>();
            if (light != null)
            {
                Undo.RecordObject(light, "Set color");
                light.color = color;
                PrefabUtility.RecordPrefabInstancePropertyModifications(light);
                return "light color";
            }

            var sprite = gameObject.GetComponent<SpriteRenderer>();
            if (sprite != null)
            {
                Undo.RecordObject(sprite, "Set color");
                sprite.color = color;
                PrefabUtility.RecordPrefabInstancePropertyModifications(sprite);
                return "sprite color";
            }

            var own = gameObject.GetComponent<Renderer>();
            var renderers = own != null
                ? new[] { own }
                : gameObject.GetComponentsInChildren<Renderer>(true).Where(r => !(r is SpriteRenderer)).ToArray();
            if (renderers.Length == 0)
            {
                throw new CommandException("This object has no renderer, sprite or light to color.");
            }

            var material = ForColor(color);
            foreach (var renderer in renderers)
            {
                Undo.RecordObject(renderer, "Set color");
                var materials = renderer.sharedMaterials;
                if (materials.Length == 0) materials = new Material[1];
                materials[0] = material;
                renderer.sharedMaterials = materials;
                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
            }

            return $"{renderers.Length} renderer(s) now use {AssetDatabase.GetAssetPath(material)}";
        }

        static Material ForColor(Color color)
        {
            var path = $"{Folder}/Color_{ColorUtility.ToHtmlStringRGBA(color)}.mat";
            var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (existing != null && Matches(existing, color)) return existing;

            var pipeline = GraphicsSettings.currentRenderPipeline;
            var shader = pipeline != null ? pipeline.defaultShader : Shader.Find("Standard");
            if (shader == null) throw new CommandException("No default shader was found for this render pipeline.");

            EnsureFolder(Folder);
            var material = new Material(shader);
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
            if (material.HasProperty("_Color")) material.SetColor("_Color", color);

            // The user may have edited the existing asset, so never overwrite it.
            if (existing != null) path = AssetDatabase.GenerateUniqueAssetPath(path);
            AssetDatabase.CreateAsset(material, path);
            return material;
        }

        static bool Matches(Material material, Color color)
        {
            var property = material.HasProperty("_BaseColor") ? "_BaseColor" : "_Color";
            if (!material.HasProperty(property)) return false;
            var current = material.GetColor(property);
            return ColorUtility.ToHtmlStringRGBA(current) == ColorUtility.ToHtmlStringRGBA(color);
        }

        public static void EnsureFolder(string folder)
        {
            var parts = folder.Split('/');
            var current = parts[0];
            for (var i = 1; i < parts.Length; i++)
            {
                var next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(current, parts[i]);
                current = next;
            }
        }
    }
}
