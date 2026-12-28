using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>
    /// Remote Build 창 설정 탭의 키 카드 넷. 맥에 무엇이 있는지 저절로 보이고, 없는 것만 펼쳐 넣는다.
    /// 스토어 키는 이 게임 몫으로 맥에 보낸다(<c>~/.truebase/keys/&lt;저장소 이름&gt;/</c> — 없으면 맥 기본 키). 서명 인증서는 맥의 빌드 키체인 하나에,
    /// Android 서명은 <c>~/.truebase/signing/&lt;저장소 이름&gt;.keystore·.json</c> 에 둔다. 비밀번호는 이 PC 에 저장하지 않는다.
    /// 보내면 맥이 먼저 확인해 보고, 안 되면 저장하지 않는다.
    /// </summary>
    internal static class MacBuildKeysSection
    {
        private static readonly Regex KeyIdPattern = new Regex(@"^[A-Z0-9]{10}$");
        private static readonly Regex IssuerPattern = new Regex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");
        private static readonly Regex KeyFileName = new Regex(@"AuthKey_([A-Z0-9]{10})\.p8$");

        /// <summary>카드 하나. <see cref="Name"/> 은 맥 명령(keys.sh status)이 찍는 이름이다.</summary>
        private sealed class Item
        {
            public string Name;
            public string Title;
            public Action DrawFields;
            public Func<bool> Ready;
            public Func<string, Task<string[]>> Send;
            public bool Open;
            public string Message;
            public bool Ok;
        }

        private static readonly Item[] Items =
        {
            new Item
            {
                Name = "App Store Connect 키", Title = "App Store Connect 키", DrawFields = DrawAsc, Send = SendAscAsync,
                Ready = () => File.Exists(_p8Path) && KeyIdPattern.IsMatch(_keyId) && IssuerPattern.IsMatch(_issuer),
            },
            new Item
            {
                Name = "Apple 배포 인증서", Title = "Apple 배포 인증서", DrawFields = DrawCertificate, Send = SendCertificateAsync,
                Ready = () => File.Exists(_p12Path),
            },
            new Item
            {
                Name = "Google Play 키", Title = "Google Play 키", DrawFields = DrawPlay, Send = SendPlayAsync,
                Ready = () => File.Exists(_playPath),
            },
            new Item
            {
                Name = "Android 서명", Title = "Android 서명", DrawFields = DrawSigning, Send = SendSigningAsync,
                Ready = () => File.Exists(_keystorePath) && _keystorePass.Length > 0,
            },
        };

        private static bool _sending;
        private static bool _loading;
        private static bool _loadAgain = true;
        private static string _loadError;
        private static Dictionary<string, string> _status;

        private static string _p8Path = "";
        private static string _keyId = "";
        private static string _issuer = "";
        private static string _p12Path = "";
        private static string _p12Pass = "";
        private static string _playPath = "";
        private static string _keystorePath;
        private static string _keystorePass = "";
        private static string _aliasPass = "";

        /// <summary>다음에 그릴 때 맥에 있는 키를 다시 묻는다.</summary>
        public static void Reload() => _loadAgain = true;

        public static void Draw(bool connected)
        {
            if (connected && _loadAgain && !_loading && Event.current.type == EventType.Layout)
                LoadStatus();

            foreach (var item in Items)
                using (MacBuildUi.Card())
                    DrawItem(item, connected);
        }

        private static void DrawItem(Item item, bool connected)
        {
            var (text, tone) = State(item, connected);
            item.Open = MacBuildUi.CardHeader(item.Title, item.Open, text, tone);
            if (!item.Open)
                return;

            if (!string.IsNullOrEmpty(_loadError))
                MacBuildUi.Message(_loadError, MacBuildTone.Error);
            using (new EditorGUI.DisabledScope(_sending || !connected))
            {
                item.DrawFields();
                MacBuildUi.Gap();
                if (MacBuildUi.RightButton(_sending ? "보내는 중…" : "맥에 등록", item.Ready()))
                    Send(item);
            }
            MacBuildUi.Message(item.Message, item.Ok ? MacBuildTone.Good : MacBuildTone.Error);
        }

        // 「맥 기본」은 이 게임 것을 넣지 않아도 맥에 있는 것으로 빌드된다는 뜻이다.
        private static (string Text, MacBuildTone Tone) State(Item item, bool connected)
        {
            if (_loading)
                return ("확인 중…", MacBuildTone.Neutral);
            if (!string.IsNullOrEmpty(_loadError))
                return ("확인 못 함", MacBuildTone.Warning);
            if (!connected || _status == null || !_status.TryGetValue(item.Name, out var value))
                return ("", MacBuildTone.Neutral);
            if (value == "없음")
                return ("없음", MacBuildTone.Warning);
            return (value.StartsWith("맥 기본", StringComparison.Ordinal) ? "맥 기본 키 사용" : "등록됨", MacBuildTone.Good);
        }

        // ── 입력칸 ──

        private static void DrawAsc()
        {
            if (MacBuildUi.FileField(".p8 파일", ref _p8Path, "p8"))
                _keyId = "";
            EditorHint.Draw("App Store Connect › 사용자 및 액세스 › 통합 › App Store Connect API 에서 받은 파일. 역할은 앱 관리 이상");
            MacBuildUi.Gap();

            // 받은 그대로인 파일은 이름에 키 ID 가 있다. 이름을 바꾼 파일일 때만 묻는다.
            var match = KeyFileName.Match(_p8Path);
            if (match.Success)
            {
                _keyId = match.Groups[1].Value;
            }
            else if (_p8Path.Length > 0)
            {
                _keyId = EditorGUILayout.TextField("키 ID", _keyId).Trim();
                Hint(_keyId, KeyIdPattern, "같은 화면 키 목록의 키 ID. 영문 대문자와 숫자 10자리", "영문 대문자와 숫자 10자리가 아닙니다");
            }

            _issuer = EditorGUILayout.TextField("Issuer ID", _issuer).Trim();
            Hint(_issuer, IssuerPattern, "같은 화면 키 목록 위의 Issuer ID", "8-4-4-4-12 자리 형식이 아닙니다");
        }

        private static void DrawCertificate()
        {
            MacBuildUi.FileField(".p12 파일", ref _p12Path, "p12");
            EditorHint.Draw("키체인 접근에서 Apple Distribution 인증서를 개인 키와 함께 내보낸 파일. 맥의 모든 게임이 함께 씀");
            MacBuildUi.Gap();
            _p12Pass = EditorGUILayout.PasswordField(".p12 비밀번호", _p12Pass);
            EditorHint.Draw(".p12 를 내보낼 때 정한 비밀번호");
        }

        private static void DrawPlay()
        {
            MacBuildUi.FileField(".json 파일", ref _playPath, "json");
            EditorHint.Draw("Google Cloud 콘솔에서 받은 서비스 계정 키. Play Console › 사용자 및 권한에서 이 계정에 출시 권한 필요");
        }

        private static void DrawSigning()
        {
            _keystorePath ??= ProjectKeystore();
            MacBuildUi.FileField("키스토어 파일", ref _keystorePath, "", Path.GetDirectoryName(Application.dataPath));
            MacBuildUi.Gap();
            _keystorePass = EditorGUILayout.PasswordField("키스토어 비밀번호", _keystorePass);
            MacBuildUi.Gap();
            _aliasPass = EditorGUILayout.PasswordField("키 비밀번호", _aliasPass);
            EditorHint.Draw("키스토어 비밀번호와 다를 때만");
        }

        // Player Settings 에 고른 키스토어가 이 PC 에 있으면 미리 채운다.
        private static string ProjectKeystore()
        {
            var path = PlayerSettings.Android.keystoreName;
            return !string.IsNullOrEmpty(path) && File.Exists(path) ? Path.GetFullPath(path) : "";
        }

        private static void Hint(string value, Regex pattern, string hint, string error) =>
            MacBuildUi.FieldNote(value.Length == 0 || pattern.IsMatch(value), hint, error);

        // ── 맥과 주고받기 ──

        private static async void LoadStatus()
        {
            _loadAgain = false;
            _loading = true;
            _loadError = null;
            try
            {
                var game = await MacBuildProjectSection.GameNameAsync();
                var bin = await MacBuildScripts.PrepareAsync();
                var (code, lines) = await MacBuildShell.RunRemoteScriptAsync($"/bin/zsh {bin}/keys.sh status {game}\n", 60_000);
                var rows = lines.Select(l => l.Split('\t')).Where(p => p.Length == 2).ToArray();
                if (code != 0 || rows.Length == 0)
                    throw new MacBuildException(string.Join(" ", lines));
                var status = new Dictionary<string, string>();
                foreach (var row in rows)
                    status[row[0]] = row[1];
                _status = status;
            }
            catch (Exception e)
            {
                _status = null;
                _loadError = "맥에 있는 키를 확인하지 못했습니다. " + e.Message;
            }
            finally
            {
                _loading = false;
                InternalEditorUtility.RepaintAllViews();
            }
        }

        private static async void Send(Item item)
        {
            _sending = true;
            item.Message = null;
            try
            {
                var notes = await item.Send(await MacBuildProjectSection.GameNameAsync());
                item.Ok = true;
                item.Message = "맥에 등록했습니다. 다음 빌드부터 씁니다." + (notes.Length > 0 ? "\n" + string.Join("\n", notes) : "");
                Reload();
            }
            catch (Exception e)
            {
                item.Ok = false;
                item.Message = "등록하지 못했습니다. " + e.Message;
            }
            finally
            {
                _sending = false;
                InternalEditorUtility.RepaintAllViews();
            }
        }

        private static async Task<string[]> SendAscAsync(string game)
        {
            var key = File.ReadAllBytes(_p8Path);
            if (key.Length > 10_000 || !Encoding.ASCII.GetString(key).Contains("BEGIN PRIVATE KEY"))
                throw new MacBuildException(".p8 파일이 App Store Connect API 키가 아닙니다.");

            var bin = await MacBuildScripts.PrepareAsync();
            var script = new StringBuilder($"set -e; umask 077; D=\"$HOME/.truebase/keys/{game}\"; mkdir -p \"$D\"; K=\"$D/AuthKey_{_keyId}.p8\"\n");
            script.Append("trap 'rm -f \"$K.new\" \"$D/asc.env.new\" \"$D/asc.env.check\"' EXIT\n");
            script.Append(MacBuildShell.RemoteFile("\"$K.new\"", key));
            script.Append($"w() {{ printf 'ASC_KEY_ID=%s\\nASC_ISSUER_ID=%s\\nASC_KEY_PATH=\"%s\"\\n' '{_keyId}' '{_issuer}' \"$1\" > \"$2\"; }}\n");
            script.Append("w \"$K.new\" \"$D/asc.env.check\"; w \"$K\" \"$D/asc.env.new\"\n");
            // 스토어가 받아 주는 키만 남긴다. 확인 전에는 쓰던 키를 건드리지 않고, 바꾼 뒤에는 옛 키 파일을 지운다.
            script.Append($"/bin/zsh {bin}/keys.sh check-asc \"$D/asc.env.check\" || exit 1\n");
            script.Append("mv -f \"$K.new\" \"$K\"; mv -f \"$D/asc.env.new\" \"$D/asc.env\"\n");
            script.Append("for f in \"$D\"/AuthKey_*.p8(N); do [[ \"$f\" == \"$K\" ]] || rm -f \"$f\"; done\n");
            return await MacBuildScripts.RunAsync(script.ToString(), 60_000);
        }

        private static async Task<string[]> SendCertificateAsync(string game)
        {
            var p12 = File.ReadAllBytes(_p12Path);
            if (p12.Length == 0 || p12.Length > 200_000)
                throw new MacBuildException(".p12 파일이 인증서 파일이 아닙니다.");

            var bin = await MacBuildScripts.PrepareAsync();
            var script = new StringBuilder("umask 077; T=$(mktemp -d) || exit 1\n");
            script.Append(MacBuildShell.RemoteFile("\"$T/c.p12\"", p12));
            script.Append(MacBuildShell.RemoteFile("\"$T/pw\"", new UTF8Encoding(false).GetBytes(_p12Pass)));
            script.Append($"/bin/zsh {bin}/keys.sh import-cert \"$T/c.p12\" \"$T/pw\"; c=$?; rm -rf \"$T\"; exit $c\n");
            var notes = await MacBuildScripts.RunAsync(script.ToString(), 60_000);
            _p12Pass = "";
            return notes;
        }

        private static async Task<string[]> SendPlayAsync(string game)
        {
            var bytes = File.ReadAllBytes(_playPath);
            JObject json;
            try
            {
                json = JObject.Parse(Encoding.UTF8.GetString(bytes));
            }
            catch (Exception)
            {
                throw new MacBuildException(".json 파일을 읽지 못했습니다.");
            }
            if ((string)json["type"] != "service_account" || json["client_email"] == null || json["private_key"] == null)
                throw new MacBuildException(".json 파일이 서비스 계정 키가 아닙니다.");

            var bin = await MacBuildScripts.PrepareAsync();
            var script = new StringBuilder($"set -e; umask 077; D=\"$HOME/.truebase/keys/{game}\"; mkdir -p \"$D\"\n");
            script.Append(MacBuildShell.RemoteFile("\"$D/play.json.new\"", bytes));
            script.Append($"if PLAY_KEY=\"$D/play.json.new\" /bin/zsh {bin}/play.sh check; then mv -f \"$D/play.json.new\" \"$D/play.json\"; " +
                          "else rm -f \"$D/play.json.new\"; exit 1; fi\n");
            return await MacBuildScripts.RunAsync(script.ToString(), 60_000);
        }

        private static async Task<string[]> SendSigningAsync(string game)
        {
            var keystore = File.ReadAllBytes(_keystorePath);
            var json = JsonConvert.SerializeObject(new Dictionary<string, string>
            {
                ["keystorePass"] = _keystorePass,
                ["aliasPass"] = _aliasPass.Length > 0 ? _aliasPass : _keystorePass,
                ["keystorePath"] = "__KEYSTORE__",
            }) + "\n";

            // 비밀번호는 명령줄에 싣지 않고 표준 입력으로 보낸다(맥의 프로세스 목록에 보이지 않게).
            // 새 키스토어는 유니티에 든 keytool 로 열어 본 뒤에만 바꾼다 — 비밀번호 오타로 멀쩡한 서명을 잃지 않게. 옛 것은 .prev 로 남긴다.
            var script = new StringBuilder("set -e; umask 077; D=\"$HOME/.truebase/signing\"; mkdir -p \"$D\"\n");
            script.Append($"G=\"$D/{game}\"; trap 'rm -f \"$G.keystore.new\" \"$G.json.tmp\" \"$G.json.new\" \"$G.pass\"' EXIT\n");
            script.Append(MacBuildShell.RemoteFile("\"$G.keystore.new\"", keystore));
            script.Append(MacBuildShell.RemoteFile("\"$G.json.tmp\"", new UTF8Encoding(false).GetBytes(json)));
            script.Append(MacBuildShell.RemoteFile("\"$G.pass\"", new UTF8Encoding(false).GetBytes(_keystorePass)));
            script.Append("KT=( /Applications/Unity/Hub/Editor/*/PlaybackEngines/AndroidPlayer/OpenJDK/bin/keytool(N) )\n");
            script.Append("if (( ${#KT} )); then\n");
            script.Append("  TB_PASS=$(cat \"$G.pass\"); export TB_PASS\n");
            script.Append("  \"${KT[1]}\" -list -keystore \"$G.keystore.new\" -storepass:env TB_PASS >/dev/null 2>&1 || { echo \"== 키스토어 비밀번호가 맞지 않거나 키스토어 파일이 아닙니다.\"; exit 1; }\n");
            script.Append("else\n");
            script.Append("  echo \"== 맥에 유니티 Android 모듈이 없어 비밀번호를 확인하지 못했습니다.\"\n");
            script.Append("fi\n");
            script.Append("for e in keystore json; do [[ -f \"$G.$e\" ]] && cp -p \"$G.$e\" \"$G.$e.prev\"; done; true\n");
            script.Append("sed \"s|__KEYSTORE__|$G.keystore|\" \"$G.json.tmp\" > \"$G.json.new\"\n");
            script.Append("mv -f \"$G.keystore.new\" \"$G.keystore\"; mv -f \"$G.json.new\" \"$G.json\"\n");
            var notes = await MacBuildScripts.RunAsync(script.ToString(), 60_000);
            _keystorePass = "";
            _aliasPass = "";
            return notes;
        }
    }
}
