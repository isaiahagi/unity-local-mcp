using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace UnityLocalMcp
{
    static class ProjectInfo
    {
        /// <summary>The project folder (the parent of Assets), with forward slashes.</summary>
        public static string Root => Path.GetDirectoryName(Application.dataPath)?.Replace('\\', '/') ?? "";

        public static string Name => Path.GetFileName(Root);

        /// <summary>A short, stable identifier for this project on this machine.</summary>
        public static string Key
        {
            get
            {
                using (var sha = SHA256.Create())
                {
                    var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(Application.dataPath));
                    return BitConverter.ToString(hash, 0, 8).Replace("-", "").ToLowerInvariant();
                }
            }
        }
    }
}
