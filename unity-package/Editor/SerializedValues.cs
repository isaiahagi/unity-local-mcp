using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityLocalMcp
{
    /// <summary>Component properties through SerializedObject, so edits support undo and prefabs.</summary>
    static class SerializedValues
    {
        const int PropertyLimit = 60;
        const int ListLimit = 10;

        // Lighting settings every renderer carries. A model rarely wants them, and they
        // crowd out what it does want. set_property still reaches them by name.
        static readonly string[] RendererLighting =
        {
            "m_RayTrac", "m_RayTraceProcedural", "m_SmallMeshCulling", "m_ForceMeshLod", "m_MeshLodSelectionBias",
            "m_LightProbe", "m_ReflectionProbeUsage", "m_ProbeAnchor", "m_ScaleInLightmap", "m_ReceiveGI",
            "m_PreserveUVs", "m_IgnoreNormalsForChartDetection", "m_ImportantGI", "m_StitchLightmapSeams",
            "m_MinimumChartSize", "m_AutoUVMax", "m_LightmapParameters",
        };

        public static JObject ReadAll(Component component)
        {
            var result = new JObject();
            var groups = new List<string>();
            var lighting = 0;
            using (var serialized = new SerializedObject(component))
            {
                foreach (var property in TopLevel(serialized))
                {
                    if (component is Renderer && RendererLighting.Any(prefix => property.name.StartsWith(prefix)))
                    {
                        lighting++;
                    }
                    else if (property.propertyType == SerializedPropertyType.Generic && !property.isArray)
                    {
                        groups.Add(property.name);
                    }
                    else if (result.Count < PropertyLimit)
                    {
                        result[property.name] = Describe(property);
                    }
                    else
                    {
                        result["(more)"] = "Further properties are not shown.";
                    }
                }
            }

            // One line for all groups: a particle system has more than twenty.
            if (groups.Count > 0) result["(groups, set a field as group.field)"] = string.Join(", ", groups);
            if (lighting > 0) result["(not shown)"] = $"{lighting} lighting settings, settable by name";
            return result;
        }

        static IEnumerable<SerializedProperty> TopLevel(SerializedObject serialized, bool hidden = false)
        {
            var property = serialized.GetIterator();
            var enterChildren = true;
            while (hidden ? property.Next(enterChildren) : property.NextVisible(enterChildren))
            {
                enterChildren = false;
                if (property.name != "m_Script") yield return property;
            }
        }

        /// <summary>Finds a property by its serialized name or by what the Inspector calls it.</summary>
        public static SerializedProperty Find(SerializedObject serialized, string name)
        {
            var wanted = Normalise(name);
            if (serialized.targetObject is Transform)
            {
                if (wanted == "position") name = "m_LocalPosition";
                else if (wanted == "rotation") name = "m_LocalRotation";
                else if (wanted == "scale") name = "m_LocalScale";
            }

            var direct = serialized.FindProperty(name);
            if (direct != null) return direct;

            // Custom Inspectors hide some fields, such as a joint's connected body.
            foreach (var hidden in new[] { false, true })
            {
                foreach (var property in TopLevel(serialized, hidden))
                {
                    if (Normalise(property.name) == wanted || Normalise(property.displayName) == wanted)
                    {
                        return property.Copy();
                    }
                }
            }

            var available = TopLevel(serialized).Select(p => p.name).Take(PropertyLimit);
            throw new CommandException(
                $"No property '{name}' on {serialized.targetObject.GetType().Name}. " +
                $"Properties: {string.Join(", ", available)}");
        }

        static string Normalise(string name)
        {
            var value = name ?? "";
            if (value.StartsWith("m_")) value = value.Substring(2);
            return new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }

        public static JToken Describe(SerializedProperty property)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Integer: return property.longValue;
                case SerializedPropertyType.ArraySize: return property.intValue;
                case SerializedPropertyType.Boolean: return property.boolValue;
                case SerializedPropertyType.Float: return Math.Round(property.doubleValue, 4);
                case SerializedPropertyType.String: return Shorten(property.stringValue);
                case SerializedPropertyType.Character: return ((char)property.intValue).ToString();
                case SerializedPropertyType.Color: return "#" + ColorUtility.ToHtmlStringRGBA(property.colorValue);
                case SerializedPropertyType.LayerMask: return property.intValue;
                case SerializedPropertyType.Enum:
                    var names = property.enumDisplayNames;
                    var index = property.enumValueIndex;
                    return index >= 0 && index < names.Length ? (JToken)names[index] : property.intValue;
                case SerializedPropertyType.Vector2: return Values.Format(property.vector2Value);
                case SerializedPropertyType.Vector3: return Values.Format(property.vector3Value);
                case SerializedPropertyType.Vector4: return Values.Format(property.vector4Value);
                case SerializedPropertyType.Vector2Int: return Values.Format((Vector2)property.vector2IntValue);
                case SerializedPropertyType.Vector3Int: return Values.Format((Vector3)property.vector3IntValue);
                case SerializedPropertyType.Quaternion: return Values.Format(property.quaternionValue.eulerAngles);
                case SerializedPropertyType.Rect:
                    var r = property.rectValue;
                    return Values.Format(new Vector4(r.x, r.y, r.width, r.height));
                case SerializedPropertyType.Bounds:
                    var b = property.boundsValue;
                    return $"center {Values.Format(b.center)} size {Values.Format(b.size)}";
                case SerializedPropertyType.ObjectReference: return DescribeReference(property.objectReferenceValue);
                default:
                    return property.isArray
                        ? DescribeList(property)
                        : $"(group; set a field with '{property.name}.fieldName')";
            }
        }

        /// <summary>Lists of objects, such as materials, are named. Other lists only report their size.</summary>
        static JToken DescribeList(SerializedProperty property)
        {
            if (!property.arrayElementType.StartsWith("PPtr")) return $"(list of {property.arraySize})";

            var items = new JArray();
            for (var i = 0; i < Math.Min(property.arraySize, ListLimit); i++)
            {
                items.Add(DescribeReference(property.GetArrayElementAtIndex(i).objectReferenceValue));
            }

            if (property.arraySize > ListLimit) items.Add($"(+{property.arraySize - ListLimit} more)");
            return items;
        }

        static string Shorten(string value) =>
            value != null && value.Length > 200 ? value.Substring(0, 200) + "..." : value ?? "";

        static string DescribeReference(Object value)
        {
            if (value == null) return "none";
            var assetPath = AssetDatabase.GetAssetPath(value);
            if (!string.IsNullOrEmpty(assetPath)) return assetPath;
            if (value is Component component) return SceneObjects.PathOf(component.gameObject);
            if (value is GameObject gameObject) return SceneObjects.PathOf(gameObject);
            return value.name;
        }

        public static void Assign(SerializedProperty property, string value)
        {
            var text = value.Trim();
            switch (property.propertyType)
            {
                case SerializedPropertyType.Integer:
                    property.longValue = Whole(text);
                    break;
                case SerializedPropertyType.Boolean:
                    property.boolValue = Truth(text);
                    break;
                case SerializedPropertyType.Float:
                    property.doubleValue = Values.Numbers(text, 1)[0];
                    break;
                case SerializedPropertyType.String:
                    property.stringValue = value;
                    break;
                case SerializedPropertyType.Character:
                    if (text.Length != 1) throw new CommandException("Expected a single character.");
                    property.intValue = text[0];
                    break;
                case SerializedPropertyType.Color:
                    property.colorValue = Values.ToColor(text);
                    break;
                case SerializedPropertyType.Enum:
                    property.enumValueIndex = EnumIndex(property, text);
                    break;
                case SerializedPropertyType.LayerMask:
                    property.intValue = LayerBits(text);
                    break;
                case SerializedPropertyType.Vector2:
                    var v2 = Values.Numbers(text, 2);
                    property.vector2Value = new Vector2(v2[0], v2[1]);
                    break;
                case SerializedPropertyType.Vector3:
                    property.vector3Value = Values.ToVector3(text);
                    break;
                case SerializedPropertyType.Vector4:
                    var v4 = Values.Numbers(text, 4);
                    property.vector4Value = new Vector4(v4[0], v4[1], v4[2], v4[3]);
                    break;
                case SerializedPropertyType.Vector2Int:
                    var i2 = Values.Numbers(text, 2);
                    property.vector2IntValue = new Vector2Int(Mathf.RoundToInt(i2[0]), Mathf.RoundToInt(i2[1]));
                    break;
                case SerializedPropertyType.Vector3Int:
                    property.vector3IntValue = Vector3Int.RoundToInt(Values.ToVector3(text));
                    break;
                case SerializedPropertyType.Quaternion:
                    var q = Values.Numbers(text, 3, 4);
                    property.quaternionValue = q.Length == 3
                        ? Quaternion.Euler(q[0], q[1], q[2])
                        : new Quaternion(q[0], q[1], q[2], q[3]);
                    break;
                case SerializedPropertyType.Rect:
                    var rect = Values.Numbers(text, 4);
                    property.rectValue = new Rect(rect[0], rect[1], rect[2], rect[3]);
                    break;
                case SerializedPropertyType.ObjectReference:
                    AssignReference(property, text);
                    break;
                default:
                    throw new CommandException(
                        $"'{property.name}' cannot be set directly. For a field inside it use '{property.name}.fieldName'.");
            }
        }

        static long Whole(string text)
        {
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
            var number = Values.Numbers(text, 1)[0];
            if (Mathf.Approximately(number, Mathf.Round(number))) return (long)Mathf.Round(number);
            throw new CommandException($"'{text}' must be a whole number.");
        }

        static bool Truth(string text)
        {
            switch (text.ToLowerInvariant())
            {
                case "true": case "1": case "yes": case "on": return true;
                case "false": case "0": case "no": case "off": return false;
                default: throw new CommandException($"'{text}' must be true or false.");
            }
        }

        static int EnumIndex(SerializedProperty property, string text)
        {
            var wanted = Normalise(text);
            var names = property.enumNames;
            var displayNames = property.enumDisplayNames;
            for (var i = 0; i < names.Length; i++)
            {
                if (Normalise(names[i]) == wanted || Normalise(displayNames[i]) == wanted) return i;
            }

            if (int.TryParse(text, out var index) && index >= 0 && index < names.Length) return index;
            throw new CommandException($"'{text}' is not an option. Use one of: {string.Join(", ", displayNames)}");
        }

        static int LayerBits(string text)
        {
            if (int.TryParse(text, out var bits)) return bits;
            if (text.Equals("everything", StringComparison.OrdinalIgnoreCase)) return ~0;
            if (text.Equals("nothing", StringComparison.OrdinalIgnoreCase)) return 0;

            var mask = 0;
            foreach (var part in text.Split(','))
            {
                var layer = LayerMask.NameToLayer(part.Trim());
                if (layer < 0) throw new CommandException($"No layer named '{part.Trim()}'.");
                mask |= 1 << layer;
            }

            return mask;
        }

        static void AssignReference(SerializedProperty property, string text)
        {
            if (text.Length == 0 || text.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                property.objectReferenceValue = null;
                return;
            }

            // property.type reads "PPtr<$Material>" or "PPtr<Material>".
            var expected = property.type.Replace("PPtr<", "").Replace(">", "").Replace("$", "");

            foreach (var candidate in Candidates(text))
            {
                if (!Fits(candidate, expected)) continue;
                property.objectReferenceValue = candidate;
                if (property.objectReferenceValue == candidate) return;
            }

            throw new CommandException($"'{property.name}' expects a {expected}, and '{text}' does not provide one.");
        }

        static IEnumerable<Object> Candidates(string text)
        {
            if (text.StartsWith("Assets/") || text.StartsWith("Packages/"))
            {
                var main = AssetDatabase.LoadMainAssetAtPath(text);
                if (main == null) throw new CommandException($"No asset at '{text}'. Use list_assets to find it.");

                var found = new List<Object> { main };
                if (main is GameObject prefab) found.AddRange(prefab.GetComponents<Component>());
                else if (!(main is SceneAsset)) found.AddRange(AssetDatabase.LoadAllAssetRepresentationsAtPath(text));
                return found;
            }

            var gameObject = SceneObjects.Resolve(text, "value");
            var objects = new List<Object> { gameObject };
            objects.AddRange(gameObject.GetComponents<Component>());
            return objects;
        }

        static bool Fits(Object candidate, string expected)
        {
            if (candidate == null) return false;
            for (var type = candidate.GetType(); type != null; type = type.BaseType)
            {
                if (type.Name == expected) return true;
            }

            return false;
        }
    }
}
