using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityLocalMcp
{
    /// <summary>
    /// Listens on 127.0.0.1 for commands from the MCP server. Each connection carries one
    /// line of JSON in and one line out. Commands run on the Unity main thread.
    /// </summary>
    [InitializeOnLoad]
    public static class BridgeServer
    {
        const int DefaultPort = 8737;
        const int PortAttempts = 20;
        const int MaxRequestBytes = 2 * 1024 * 1024;
        const int MainThreadTimeoutMs = 30000;
        const int ProtocolVersion = 1;
        const string PortKey = "UnityLocalMcp.Port";
        const string TokenKey = "UnityLocalMcp.Token";
        const string StoppedKey = "UnityLocalMcp.StoppedByUser";
        const string StartedKey = "UnityLocalMcp.StartedAt";

        static readonly ConcurrentQueue<Job> Jobs = new ConcurrentQueue<Job>();
        static TcpListener s_Listener;
        static volatile bool s_Stopping;
        static int s_InFlight;
        static string s_Token;
        static string s_DiscoveryPath;

        public static bool IsRunning => s_Listener != null;
        public static int Port { get; private set; }
        public static string LastError { get; private set; }

        static BridgeServer()
        {
            // Unity loads editor code in import worker processes too. They must not listen.
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            if (Application.isBatchMode && Environment.GetEnvironmentVariable("UNITY_MCP_BATCHMODE") != "1") return;

            EditorApplication.update += Pump;
            AssemblyReloadEvents.beforeAssemblyReload += () => Shutdown(removeDiscoveryFile: false);
            EditorApplication.quitting += () => Shutdown(removeDiscoveryFile: true);

            if (BridgeSettings.AutoStart && !SessionState.GetBool(StoppedKey, false)) Start();
        }

        public static void StartByUser()
        {
            SessionState.SetBool(StoppedKey, false);
            Start();
        }

        public static void StopByUser()
        {
            SessionState.SetBool(StoppedKey, true);
            Shutdown(removeDiscoveryFile: true);
        }

        static void Start()
        {
            if (IsRunning) return;
            LastError = null;
            s_Stopping = false;

            // Kept for the whole editor session so clients survive domain reloads.
            s_Token = SessionState.GetString(TokenKey, "");
            if (s_Token.Length == 0)
            {
                s_Token = NewToken();
                SessionState.SetString(TokenKey, s_Token);
            }

            var preferred = SessionState.GetInt(PortKey, DefaultPort);
            for (var attempt = 0; attempt <= PortAttempts; attempt++)
            {
                var port = attempt == 0 ? preferred : DefaultPort + attempt - 1;
                var listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    if (Application.platform == RuntimePlatform.WindowsEditor) listener.ExclusiveAddressUse = true;
                    listener.Start();
                }
                catch (SocketException e)
                {
                    LastError = e.Message;
                    continue;
                }

                s_Listener = listener;
                Port = port;
                LastError = null;
                SessionState.SetInt(PortKey, port);
                break;
            }

            if (s_Listener == null)
            {
                Debug.LogWarning($"[Unity Local MCP] No free port from {DefaultPort}: {LastError}");
                return;
            }

            try
            {
                WriteDiscoveryFile();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                LastError = "Could not write the discovery file: " + e.Message;
                Debug.LogWarning("[Unity Local MCP] " + LastError);
                Shutdown(removeDiscoveryFile: false);
                return;
            }

            var active = s_Listener;
            new Thread(() => AcceptLoop(active)) { IsBackground = true, Name = "Unity Local MCP" }.Start();
        }

        static void Shutdown(bool removeDiscoveryFile)
        {
            if (s_Listener != null)
            {
                s_Stopping = true;
                s_Listener.Stop();
                s_Listener = null;

                // Tell waiting clients their command never ran, so they can resend it.
                while (Jobs.TryDequeue(out var job))
                {
                    if (job.TryCancel()) job.Reply(Failure("Unity is reloading.", retry: true));
                }

                // Give replies that are ready a moment to leave before the domain unloads.
                var deadline = DateTime.UtcNow.AddSeconds(1);
                while (Volatile.Read(ref s_InFlight) > 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            }

            if (removeDiscoveryFile)
            {
                try
                {
                    var path = s_DiscoveryPath ?? DiscoveryPath();
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    Debug.LogWarning("[Unity Local MCP] Could not delete the discovery file: " + e.Message);
                }
            }
        }

        static void AcceptLoop(TcpListener listener)
        {
            while (!s_Stopping)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (Exception e) when (e is SocketException || e is ObjectDisposedException || e is InvalidOperationException)
                {
                    return;
                }

                ThreadPool.QueueUserWorkItem(_ => Serve(client));
            }
        }

        static void Serve(TcpClient client)
        {
            using (client)
            {
                var counted = false;
                try
                {
                    client.ReceiveTimeout = 10000;
                    client.SendTimeout = 10000;
                    var stream = client.GetStream();
                    var line = ReadLine(stream);
                    if (line == null) return;

                    Interlocked.Increment(ref s_InFlight);
                    counted = true;
                    var bytes = Encoding.UTF8.GetBytes(Handle(line).ToString(Formatting.None) + "\n");
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
                catch (Exception e) when (e is IOException || e is SocketException || e is ObjectDisposedException)
                {
                    // The client went away. Nothing to report to.
                }
                finally
                {
                    if (counted) Interlocked.Decrement(ref s_InFlight);
                }
            }
        }

        static string ReadLine(Stream stream)
        {
            var buffer = new byte[8192];
            using (var received = new MemoryStream())
            {
                while (received.Length <= MaxRequestBytes)
                {
                    var read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0) return null;
                    var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
                    received.Write(buffer, 0, newline >= 0 ? newline : read);
                    if (newline >= 0) return Encoding.UTF8.GetString(received.ToArray());
                }
            }

            return null;
        }

        static JObject Handle(string line)
        {
            JObject request;
            try
            {
                // DateParseHandling.None keeps strings (such as file contents) exactly as sent.
                using (var reader = new JsonTextReader(new StringReader(line)) { DateParseHandling = DateParseHandling.None })
                {
                    request = JObject.Load(reader);
                }
            }
            catch (JsonException)
            {
                return Failure("The request is not valid JSON.");
            }

            if (!TokenMatches(request["token"])) return Failure("unauthorized");

            var command = request["command"]?.Type == JTokenType.String ? (string)request["command"] : "";
            var job = new Job(command, request["params"] as JObject ?? new JObject());
            Jobs.Enqueue(job);
            if (s_Stopping && job.TryCancel()) return Failure("Unity is reloading.", retry: true);

            if (!job.Wait(MainThreadTimeoutMs))
            {
                if (job.TryCancel())
                {
                    return Failure("Unity is busy (a dialog, import or compile is blocking it). Nothing was changed.");
                }

                if (!job.Wait(MainThreadTimeoutMs))
                {
                    return Failure("The command is still running in Unity. Check the editor before retrying.");
                }
            }

            return job.Response;
        }

        static void Pump()
        {
            while (Jobs.TryDequeue(out var job))
            {
                if (!job.TryStart()) continue;
                try
                {
                    var result = CommandRouter.Execute(job.Command, job.Parameters);
                    job.Reply(new JObject { ["ok"] = true, ["result"] = result });
                }
                catch (CommandException e)
                {
                    job.Reply(Failure(e.Message));
                }
                catch (Exception e)
                {
                    job.Reply(Failure($"{e.GetType().Name}: {e.Message}"));
                }
            }
        }

        static JObject Failure(string message, bool retry = false)
        {
            var response = new JObject { ["ok"] = false, ["error"] = message };
            if (retry) response["retry"] = true;
            return response;
        }

        static bool TokenMatches(JToken token)
        {
            if (token == null || token.Type != JTokenType.String) return false;
            var supplied = Encoding.UTF8.GetBytes((string)token);
            var expected = Encoding.UTF8.GetBytes(s_Token);
            if (supplied.Length != expected.Length) return false;
            var difference = 0;
            for (var i = 0; i < expected.Length; i++) difference |= supplied[i] ^ expected[i];
            return difference == 0;
        }

        static string NewToken()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        static string DiscoveryPath()
        {
            var home = Environment.GetEnvironmentVariable("UNITY_MCP_HOME");
            if (string.IsNullOrEmpty(home))
            {
                home = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".unity-local-mcp");
            }

            return Path.Combine(home, "instances", ProjectInfo.Key + ".json");
        }

        static void WriteDiscoveryFile()
        {
            s_DiscoveryPath = DiscoveryPath();
            Directory.CreateDirectory(Path.GetDirectoryName(s_DiscoveryPath));

            var startedAt = SessionState.GetString(StartedKey, "");
            if (startedAt.Length == 0)
            {
                startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                SessionState.SetString(StartedKey, startedAt);
            }

            var info = new JObject
            {
                ["protocol"] = ProtocolVersion,
                ["port"] = Port,
                ["token"] = s_Token,
                ["projectName"] = ProjectInfo.Name,
                ["projectPath"] = ProjectInfo.Root,
                ["unityVersion"] = Application.unityVersion,
                ["startedAt"] = long.Parse(startedAt),
            };

            var temporary = s_DiscoveryPath + ".tmp";
            File.WriteAllText(temporary, string.Empty);
            RestrictToOwner(temporary);
            File.WriteAllText(temporary, info.ToString(Formatting.Indented));
            if (File.Exists(s_DiscoveryPath)) File.Delete(s_DiscoveryPath);
            File.Move(temporary, s_DiscoveryPath);
        }

        [DllImport("libc", SetLastError = true)]
        static extern int chmod(string path, int mode);

        /// <summary>The file holds the access token, so only its owner may read it.</summary>
        static void RestrictToOwner(string path)
        {
            // On Windows the user profile folder is already private to the user.
            if (Application.platform == RuntimePlatform.WindowsEditor) return;
            try
            {
                chmod(path, 0x180); // 0600
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                Debug.LogWarning("[Unity Local MCP] Could not restrict the discovery file: " + e.Message);
            }
        }

        sealed class Job
        {
            const int Pending = 0;
            const int Running = 1;
            const int Cancelled = 2;

            readonly ManualResetEventSlim _done = new ManualResetEventSlim(false);
            int _state = Pending;

            public Job(string command, JObject parameters)
            {
                Command = command;
                Parameters = parameters;
            }

            public string Command { get; }
            public JObject Parameters { get; }
            public JObject Response { get; private set; }

            public bool TryStart() => Interlocked.CompareExchange(ref _state, Running, Pending) == Pending;

            public bool TryCancel() => Interlocked.CompareExchange(ref _state, Cancelled, Pending) == Pending;

            public void Reply(JObject response)
            {
                Response = response;
                _done.Set();
            }

            public bool Wait(int milliseconds) => _done.Wait(milliseconds);
        }
    }
}
