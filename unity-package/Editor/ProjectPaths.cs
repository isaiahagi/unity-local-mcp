using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace UnityLocalMcp
{
    /// <summary>Keeps file access inside the project.</summary>
    static class ProjectPaths
    {
        public static string Normalise(string path)
        {
            var value = (path ?? "").Trim().Replace('\\', '/');
            while (value.StartsWith("./")) value = value.Substring(2);

            var parts = value.Split('/');
            var invalid = Path.GetInvalidFileNameChars();
            if (value.Length == 0 || parts.Any(p =>
                    p.Length == 0 || p == "." || p == ".." || p.IndexOfAny(invalid) >= 0 ||
                    p.IndexOf(':') >= 0 || p.EndsWith(" ") || p.EndsWith(".")))
            {
                throw new CommandException($"'{path}' is not a valid project path. Use one like Assets/Scripts/Name.cs.");
            }

            return value;
        }

        /// <summary>The full path of a file under Assets/, refusing anything that escapes it.</summary>
        public static string InAssets(string path)
        {
            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
            {
                throw new CommandException("The path must start with 'Assets/'.");
            }

            return Inside(Application.dataPath, path.Substring("Assets/".Length));
        }

        public static string ForReading(string path)
        {
            if (path.StartsWith("Assets/", StringComparison.Ordinal)) return InAssets(path);

            if (path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
                var prefix = package == null ? null : package.assetPath + "/";
                if (prefix != null && path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return Inside(package.resolvedPath, path.Substring(prefix.Length));
                }

                throw new CommandException($"No installed package contains '{path}'.");
            }

            throw new CommandException("The path must start with 'Assets/' or 'Packages/'.");
        }

        static string Inside(string folder, string relative)
        {
            var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new CommandException("That path points outside the project.");
            }

            return full;
        }
    }
}
