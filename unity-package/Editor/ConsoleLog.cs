using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace UnityLocalMcp
{
    /// <summary>Remembers recent console messages and compiler output across domain reloads.</summary>
    [InitializeOnLoad]
    static class ConsoleLog
    {
        const int Capacity = 200;
        const int MaxMessageLength = 500;
        const string StateKey = "UnityLocalMcp.Console";

        static readonly object Gate = new object();
        static readonly Regex CompilerLine = new Regex(@"\(\d+,\d+\): (error|warning) CS\d+:");
        static Buffer s_Buffer = new Buffer();

        sealed class Entry
        {
            public string Level;
            public string Message;
        }

        sealed class Buffer
        {
            public List<Entry> Logs = new List<Entry>();
            public List<Entry> Compile = new List<Entry>();
        }

        static ConsoleLog()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;

            var saved = SessionState.GetString(StateKey, "");
            if (saved.Length > 0)
            {
                try
                {
                    s_Buffer = JsonConvert.DeserializeObject<Buffer>(saved) ?? new Buffer();
                }
                catch (JsonException)
                {
                    s_Buffer = new Buffer();
                }
            }

            Application.logMessageReceivedThreaded += OnLog;
            CompilationPipeline.compilationStarted += _ =>
            {
                lock (Gate) s_Buffer.Compile.Clear();
            };
            CompilationPipeline.assemblyCompilationFinished += OnCompiled;
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                lock (Gate) SessionState.SetString(StateKey, JsonConvert.SerializeObject(s_Buffer));
            };
        }

        static void OnLog(string message, string stackTrace, LogType type)
        {
            // Compiler output arrives here too. It is kept in its own list, which a new
            // compile clears, so fixed errors do not linger.
            if (CompilerLine.IsMatch(message)) return;

            var level = type == LogType.Log ? "log" : type == LogType.Warning ? "warning" : "error";
            if (level == "error" && !string.IsNullOrEmpty(stackTrace))
            {
                message += " | at " + stackTrace.Split('\n')[0];
            }

            lock (Gate)
            {
                s_Buffer.Logs.Add(new Entry { Level = level, Message = Shorten(message) });
                if (s_Buffer.Logs.Count > Capacity) s_Buffer.Logs.RemoveRange(0, s_Buffer.Logs.Count - Capacity);
            }
        }

        static void OnCompiled(string assembly, CompilerMessage[] messages)
        {
            lock (Gate)
            {
                foreach (var message in messages)
                {
                    if (s_Buffer.Compile.Count >= Capacity) break;
                    s_Buffer.Compile.Add(new Entry
                    {
                        Level = message.type == CompilerMessageType.Error ? "error" : "warning",
                        Message = Shorten(message.message),
                    });
                }
            }
        }

        static string Shorten(string message) =>
            message.Length > MaxMessageLength ? message.Substring(0, MaxMessageLength) + "..." : message;

        /// <summary>level is "error", "warning" (warnings and errors) or anything else for everything.</summary>
        public static string Read(string level, int limit)
        {
            bool Wanted(Entry e) =>
                level == "error" ? e.Level == "error" :
                level == "warning" ? e.Level != "log" :
                true;

            var output = new StringBuilder();
            lock (Gate)
            {
                // Errors first, so they survive the limit.
                var compile = s_Buffer.Compile.Where(Wanted)
                    .OrderBy(e => e.Level == "error" ? 0 : 1)
                    .Take(limit)
                    .ToList();
                if (compile.Count > 0)
                {
                    output.Append("Compiler:\n");
                    foreach (var entry in compile) output.Append(entry.Message).Append('\n');
                }

                var logs = s_Buffer.Logs.Where(Wanted).ToList();
                if (logs.Count > 0)
                {
                    output.Append("Console (newest last):\n");
                    foreach (var entry in logs.Skip(Math.Max(0, logs.Count - limit)))
                    {
                        output.Append('[').Append(entry.Level).Append("] ").Append(entry.Message).Append('\n');
                    }
                }
            }

            if (EditorUtility.scriptCompilationFailed)
            {
                output.Append("Scripts currently fail to compile.");
                if (output.Length < 60) output.Append(" Fix or rewrite a script to see the compiler messages again.");
            }

            return output.Length == 0 ? "No matching console messages." : output.ToString().TrimEnd();
        }
    }
}
