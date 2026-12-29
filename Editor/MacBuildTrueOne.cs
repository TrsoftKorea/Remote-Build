using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>
    /// 트루원 콘솔의 「인증키」에 보관한 키를 받아 온다. 브라우저로 트루원을 열어 그 사람이 로그인하고 허용하면,
    /// 트루원이 한 번만 쓰는 코드를 이 PC(127.0.0.1)로 돌려보내고 그 코드로 키를 받는다. 받은 키는 메모리에만 둔다.
    /// 코드를 받는 곳은 늘 브라우저가 떠 있는 PC 다 — 남이 만든 링크를 눌러 허용해도 키가 그 남에게 가지 않는다.
    /// </summary>
    internal static class MacBuildTrueOne
    {
        public const string AppleConnect = "apple-connect";
        public const string AppleCertificate = "apple-cert";
        public const string GooglePlay = "google-play";
        public const string AndroidSign = "android-sign";

        internal static string BaseUrl = "https://one.truesoft.kr";
        internal static Action<string> OpenBrowser = Application.OpenURL;

        private const int WaitMinutes = 5;
        private const int TimeoutSeconds = 30;
        private const int MaxRequestBytes = 8192;

        private static CancellationTokenSource _waiting;

        internal sealed class Key
        {
            public string Kind;
            public string File;
            public byte[] Data;
            public Dictionary<string, string> Fields;
            public Dictionary<string, string> Secrets;

            public string Field(string id) => Fields.TryGetValue(id, out var value) ? value : "";
            public string Secret(string id) => Secrets.TryGetValue(id, out var value) ? value : "";
        }

        /// <summary>브라우저에서 허용하기를 기다리는 중이면 그만둔다.</summary>
        public static void Cancel() => _waiting?.Cancel();

        /// <summary>브라우저에서 고르고 허용한 키를 받는다. 그만두면 <see cref="OperationCanceledException"/>.</summary>
        public static async Task<List<Key>> FetchAsync(string game)
        {
            var verifier = RandomText();
            var state = RandomText();
            string challenge;
            using (var sha = SHA256.Create())
                challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));

            using var cancel = new CancellationTokenSource();
            _waiting = cancel;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var answer = Task.Run(() => WaitForCodeAsync(listener, state, cancel.Token));
                OpenBrowser($"{BaseUrl}/keys/send?port={port}&state={state}&challenge={challenge}&game={Uri.EscapeDataString(game)}" +
                            $"&kinds={AppleConnect},{AppleCertificate},{GooglePlay},{AndroidSign}");
                var code = await answer;
                return await ClaimAsync(code, verifier, cancel.Token);
            }
            finally
            {
                listener.Stop();
                if (_waiting == cancel)
                    _waiting = null;
            }
        }

        // ── 브라우저가 돌아오는 자리 ──

        private static async Task<string> WaitForCodeAsync(TcpListener listener, string state, CancellationToken cancel)
        {
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(WaitMinutes));
            using var onTimeout = timeout.Token.Register(() => result.TrySetException(
                new MacBuildException($"{WaitMinutes}분 동안 브라우저에서 허용하지 않아 그만뒀습니다. 다시 가져오세요.")));
            using var onCancel = cancel.Register(() => result.TrySetCanceled());

            _ = Accept();
            return await result.Task.ConfigureAwait(false);

            async Task Accept()
            {
                while (!result.Task.IsCompleted)
                {
                    TcpClient client;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is ObjectDisposedException || e is SocketException || e is InvalidOperationException)
                    {
                        return; // 받기를 끝내며 닫았다.
                    }
                    // 브라우저는 내용 없는 연결을 미리 열어 두기도 한다. 하나가 말이 없어도 다음 연결을 받는다.
                    _ = AnswerAsync(client, state, result);
                }
            }
        }

        private static async Task AnswerAsync(TcpClient client, string state, TaskCompletionSource<string> result)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var query = ParseQuery(await ReadRequestLineAsync(stream).ConfigureAwait(false));
                    // 다른 프로그램이나 사이트가 이 포트를 두드린 것. 기다리던 답이 아니므로 계속 기다린다.
                    if (query == null || !query.TryGetValue("state", out var got) || got != state)
                    {
                        await ReplyAsync(stream, "404 Not Found", "").ConfigureAwait(false);
                        return;
                    }

                    var allowed = query.TryGetValue("code", out var code) && code.Length > 0;
                    await ReplyAsync(stream, "200 OK", allowed
                        ? "유니티에서 이어집니다. 이 탭은 닫아도 됩니다."
                        : "가져오지 않았습니다. 이 탭은 닫아도 됩니다.").ConfigureAwait(false);
                    if (allowed)
                        result.TrySetResult(code);
                    else
                        result.TrySetCanceled();
                }
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is SocketException || e is InvalidOperationException)
            {
                // 브라우저가 먼저 끊었다.
            }
        }

        private static async Task<string> ReadRequestLineAsync(NetworkStream stream)
        {
            var buffer = new byte[MaxRequestBytes];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer, length, buffer.Length - length).ConfigureAwait(false);
                if (read == 0)
                    break;
                length += read;
                var text = Encoding.ASCII.GetString(buffer, 0, length);
                // 머리글을 다 읽은 뒤에 답한다. 남기고 닫으면 브라우저가 연결 오류로 본다.
                if (text.Contains("\r\n\r\n"))
                    return text.Substring(0, text.IndexOf("\r\n", StringComparison.Ordinal));
            }
            return "";
        }

        /// <summary><c>GET /?code=…&amp;state=… HTTP/1.1</c> 의 값. 그 꼴이 아니면 null.</summary>
        private static Dictionary<string, string> ParseQuery(string requestLine)
        {
            var parts = requestLine.Split(' ');
            if (parts.Length != 3 || parts[0] != "GET" || !parts[1].StartsWith("/?", StringComparison.Ordinal))
                return null;
            var values = new Dictionary<string, string>();
            foreach (var pair in parts[1].Substring(2).Split('&'))
            {
                var at = pair.IndexOf('=');
                if (at > 0)
                    values[pair.Substring(0, at)] = Uri.UnescapeDataString(pair.Substring(at + 1));
            }
            return values;
        }

        private static async Task ReplyAsync(NetworkStream stream, string status, string message)
        {
            var body = Encoding.UTF8.GetBytes("<!doctype html><html lang=\"ko\"><meta charset=\"utf-8\"><title>Remote Build</title>" +
                                              $"<body style=\"font-family:sans-serif;padding:48px;text-align:center\"><p>{message}</p></body></html>");
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
                                               "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
        }

        // ── 키 받기 ──

        private static async Task<List<Key>> ClaimAsync(string code, string verifier, CancellationToken cancel)
        {
            var body = JsonConvert.SerializeObject(new Dictionary<string, string> { ["code"] = code, ["verifier"] = verifier });
            using var request = new UnityWebRequest(BaseUrl + "/keys/claim", "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = TimeoutSeconds,
                redirectLimit = 0,
            };
            request.SetRequestHeader("Content-Type", "application/json");
            var operation = request.SendWebRequest();
            while (!operation.isDone)
                await Task.Delay(50, cancel);
            cancel.ThrowIfCancellationRequested();

            JObject reply = null;
            try
            {
                reply = JObject.Parse(request.downloadHandler.text ?? "");
            }
            catch (JsonException)
            {
                // 아래에서 연결 오류로 알린다.
            }

            if (request.responseCode != 200 || !(reply?["keys"] is JArray keys))
            {
                var error = reply?["error"]?.Type == JTokenType.String ? (string)reply["error"] : null;
                throw new MacBuildException("트루원에서 키를 받지 못했습니다. " +
                                            (string.IsNullOrWhiteSpace(error) ? $"{request.error} (HTTP {request.responseCode})" : error));
            }

            try
            {
                return keys.Select(k => new Key
                {
                    Kind = (string)k["kind"] ?? "",
                    File = (string)k["file"] ?? "",
                    Data = FromBase64Url((string)k["data"] ?? ""),
                    Fields = Texts(k["fields"]),
                    Secrets = Texts(k["secrets"]),
                }).ToList();
            }
            catch (Exception e) when (e is FormatException || e is ArgumentException || e is InvalidOperationException)
            {
                throw new MacBuildException("트루원에서 받은 키를 읽지 못했습니다. 패키지를 새 버전으로 올린 뒤 다시 가져오세요.");
            }
        }

        private static Dictionary<string, string> Texts(JToken token) =>
            token is JObject values ? values.Properties().ToDictionary(p => p.Name, p => (string)p.Value ?? "") : new Dictionary<string, string>();

        private static string RandomText()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(bytes);
            return Base64Url(bytes);
        }

        private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] FromBase64Url(string text)
        {
            var padded = text.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
        }
    }
}
