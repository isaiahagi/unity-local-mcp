using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace UnityLocalMcp
{
    /// <summary>Reads and writes the short text forms models use for values.</summary>
    static class Values
    {
        static readonly Dictionary<string, Color> NamedColors =
            new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
            {
                { "red", Color.red },
                { "green", Color.green },
                { "blue", Color.blue },
                { "yellow", Color.yellow },
                { "cyan", Color.cyan },
                { "magenta", Color.magenta },
                { "white", Color.white },
                { "black", Color.black },
                { "gray", Color.gray },
                { "grey", Color.gray },
                { "orange", new Color(1f, 0.5f, 0f) },
                { "purple", new Color(0.5f, 0f, 0.5f) },
                { "pink", new Color(1f, 0.4f, 0.7f) },
                { "brown", new Color(0.45f, 0.27f, 0.1f) },
            };

        public static string Format(float value) => value.ToString("0.####", CultureInfo.InvariantCulture);

        public static string Format(Vector2 v) => $"{Format(v.x)},{Format(v.y)}";

        public static string Format(Vector3 v) => $"{Format(v.x)},{Format(v.y)},{Format(v.z)}";

        public static string Format(Vector4 v) => $"{Format(v.x)},{Format(v.y)},{Format(v.z)},{Format(v.w)}";

        public static float[] Numbers(string text, params int[] allowedCounts)
        {
            var parts = (text ?? "")
                .Trim()
                .Trim('(', ')', '[', ']')
                .Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var numbers = new float[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) ||
                    float.IsNaN(numbers[i]) || float.IsInfinity(numbers[i]))
                {
                    throw new CommandException($"'{text}' is not a list of numbers.");
                }
            }

            if (!allowedCounts.Contains(numbers.Length))
            {
                throw new CommandException(
                    $"'{text}' needs {string.Join(" or ", allowedCounts)} numbers separated by commas.");
            }

            return numbers;
        }

        public static Vector3 ToVector3(string text)
        {
            var n = Numbers(text, 3);
            return new Vector3(n[0], n[1], n[2]);
        }

        public static Color ToColor(string text)
        {
            var value = (text ?? "").Trim();
            if (NamedColors.TryGetValue(value, out var named)) return named;

            var hex = value.StartsWith("#") ? value : "#" + value;
            if ((value.StartsWith("#") || value.Length == 6) && ColorUtility.TryParseHtmlString(hex, out var parsed))
            {
                return parsed;
            }

            if (value.Contains(","))
            {
                var n = Numbers(value, 3, 4);
                // Accept both 0-1 and 0-255 channels.
                var divisor = n.Take(3).Any(c => c > 1f) ? 255f : 1f;
                var alpha = n.Length == 4 ? (n[3] > 1f ? n[3] / 255f : n[3]) : 1f;
                return new Color(n[0] / divisor, n[1] / divisor, n[2] / divisor, alpha);
            }

            throw new CommandException(
                $"Unknown color '{text}'. Use #RRGGBB, 'r,g,b' or one of: {string.Join(", ", NamedColors.Keys)}.");
        }
    }
}
