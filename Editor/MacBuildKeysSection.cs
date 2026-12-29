using System;
using System.Collections.Generic;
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
    /// Remote Build 창 설정 탭의 키 카드. 맥에 무엇이 있는지 저절로 보이고, 트루원에 보관한 키를 받아 맥에 등록한다(<see cref="MacBuildTrueOne"/>).
    /// 스토어 키는 이 게임 몫으로 맥에 보낸다(<c>~/.truebase/keys/&lt;저장소 이름&gt;/</c> — 없으면 맥 기본 키). 서명 인증서는 맥의 빌드 키체인 하나에,
    /// Android 서명은 <c>~/.truebase/signing/&lt;저장소 이름&gt;.keystore·.json</c> 에 둔다. 키와 비밀번호는 이 PC 에 저장하지 않는다.
    /// 보내면 맥이 먼저 확인해 보고, 안 되면 저장하지 않는다. 확인하는 동안의 파일은 <c>$TB_TMP</c> 에만 둔다(<see cref="MacBuildShell.RunRemoteScriptAsync"/>).
    /// </summary>
    internal static class MacBuildKeysSection
    {
        // 맥 스크립트 글에 그대로 끼우는 값이라 형식이 맞을 때만 쓴다.
        private static readonly Regex KeyIdPattern = new Regex(@"\A[A-Z0-9]{10}\z");
        private static readonly Regex IssuerPattern = new Regex(@"\A[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\z");

        /// <summary>키 하나. <see cref="Name"/> 은 화면 이름이자 맥 명령(keys.sh status)이 찍는 이름, <see cref="Kind"/> 는 트루원의 종류.</summary>
        private sealed class Item
        {
            public string Name;
            public string Kind;
            /// <summary>맥에 등록하고, 알아야 할 것이 있으면 그 글을 돌려준다.</summary>
            public Func<MacBuildTrueOne.Key, string, Task<string>> Send;
            public string Message;
            public bool Failed;
            public bool Registered;
        }

        private static readonly Item[] Items =
        {
            new Item { Name = "App Store Connect 키", Kind = MacBuildTrueOne.AppleConnect, Send = SendAscAsync },
            new Item { Name = "Apple 배포 인증서", Kind = MacBuildTrueOne.AppleCertificate, Send = SendCertificateAsync },
            new Item { Name = "Google Play 키", Kind = MacBuildTrueOne.GooglePlay, Send = SendPlayAsync },
            new Item { Name = "Android 서명", Kind = MacBuildTrueOne.AndroidSign, Send = SendSigningAsync },
        };

        private static bool _open = true;
        private static bool _waiting;
        private static bool _sending;
        private static string _error;
        private static bool _loading;
        private static bool _loadAgain = true;
        private static string _loadError;
        private static Dictionary<string, string> _status;

        /// <summary>다음에 그릴 때 맥에 있는 키를 다시 묻는다.</summary>
        public static void Reload()
        {
            _loadAgain = true;
            foreach (var item in Items)
                item.Registered = false;
        }

        public static void Draw(bool connected)
        {
            if (connected && _loadAgain && !_loading && Event.current.type == EventType.Layout)
                LoadStatus();

            using (MacBuildUi.Card())
            {
                var (text, tone) = Summary(connected);
                _open = MacBuildUi.CardHeader("스토어 키와 서명", _open, text, tone);
                if (!_open)
                    return;

                MacBuildUi.Message(_loadError, MacBuildTone.Error);
                foreach (var item in Items)
                {
                    var (state, stateTone) = State(item, connected);
                    MacBuildUi.StateRow(item.Name, state, stateTone);
                    MacBuildUi.Message(item.Message, item.Failed ? MacBuildTone.Error : MacBuildTone.Warning);
                }
                MacBuildUi.Gap();
                DrawFetch(connected);
            }
        }

        private static void DrawFetch(bool connected)
        {
            if (_waiting)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    MacBuildUi.StatusLabel("브라우저에서 보낼 키를 고르고 허용해 주세요", MacBuildTone.Neutral, true);
                    if (MacBuildUi.Button("취소"))
                        MacBuildTrueOne.Cancel();
                }
                return;
            }

            if (MacBuildUi.RightButton(_sending ? "맥에 등록하는 중…" : "트루원에서 가져오기", connected && !_sending && !_loading))
                Fetch();
            MacBuildUi.Message(_error, MacBuildTone.Error);
        }

        private static (string Text, MacBuildTone Tone) Summary(bool connected)
        {
            if (_loading)
                return ("확인 중…", MacBuildTone.Neutral);
            if (!string.IsNullOrEmpty(_loadError))
                return ("확인 못 함", MacBuildTone.Warning);
            return connected ? ("", MacBuildTone.Neutral) : ("맥 연결 필요", MacBuildTone.Warning);
        }

        // 「맥 기본」은 이 게임 것을 넣지 않아도 맥에 있는 것으로 빌드된다는 뜻이다.
        private static (string Text, MacBuildTone Tone) State(Item item, bool connected)
        {
            if (item.Registered)
                return ("방금 등록됨", MacBuildTone.Good);
            if (!connected || _loading || _status == null || !_status.TryGetValue(item.Name, out var value))
                return ("", MacBuildTone.Neutral);
            if (value == "없음")
                return ("없음", MacBuildTone.Warning);
            return (value.StartsWith("맥 기본", StringComparison.Ordinal) ? "맥 기본 키 사용" : "등록됨", MacBuildTone.Good);
        }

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

        /// <summary>트루원에서 받은 키를 하나씩 맥에 등록한다. 하나가 안 돼도 나머지는 이어 간다.</summary>
        private static async void Fetch()
        {
            _waiting = true;
            _error = null;
            foreach (var item in Items)
            {
                item.Message = null;
                item.Failed = false;
                item.Registered = false;
            }
            // 다시 컴파일되면 기다리던 브라우저의 답도, 맥에 보내던 키도 끊긴다. 끝날 때까지 미룬다.
            EditorApplication.LockReloadAssemblies();
            try
            {
                var game = await MacBuildProjectSection.GameNameAsync();
                var keys = await MacBuildTrueOne.FetchAsync(game);
                _waiting = false;
                _sending = true;
                InternalEditorUtility.RepaintAllViews();
                foreach (var item in Items)
                {
                    var key = keys.FirstOrDefault(k => k.Kind == item.Kind);
                    if (key != null)
                        await RegisterAsync(item, key, game);
                }
            }
            catch (OperationCanceledException)
            {
                // 창이나 브라우저에서 그만뒀다.
            }
            catch (Exception e)
            {
                _error = e.Message;
            }
            finally
            {
                _waiting = false;
                _sending = false;
                _loadAgain = true;
                EditorApplication.UnlockReloadAssemblies();
                InternalEditorUtility.RepaintAllViews();
            }
        }

        private static async Task RegisterAsync(Item item, MacBuildTrueOne.Key key, string game)
        {
            try
            {
                item.Message = await item.Send(key, game);
                item.Registered = true;
            }
            catch (Exception e)
            {
                item.Failed = true;
                item.Message = "등록하지 못했습니다. " + e.Message;
            }
            InternalEditorUtility.RepaintAllViews();
        }

        private static async Task<string> SendAscAsync(MacBuildTrueOne.Key key, string game)
        {
            if (key.Data.Length > 10_000 || !Encoding.ASCII.GetString(key.Data).Contains("BEGIN PRIVATE KEY"))
                throw new MacBuildException("트루원에 보관한 파일이 App Store Connect API 키가 아닙니다.");
            var keyId = key.Field("keyId");
            var issuer = key.Field("issuerId");
            if (!KeyIdPattern.IsMatch(keyId))
                throw new MacBuildException("트루원 인증키의 Key ID가 맞지 않습니다. 트루원에서 교체한 뒤 다시 가져오세요.");
            if (!IssuerPattern.IsMatch(issuer))
                throw new MacBuildException("트루원 인증키에 Issuer ID가 없습니다. 트루원에서 교체하며 넣은 뒤 다시 가져오세요.");

            var bin = await MacBuildScripts.PrepareAsync();
            var script = new StringBuilder($"set -e; umask 077; D=\"$HOME/.truebase/keys/{game}\"; mkdir -p \"$D\"; K=\"$D/AuthKey_{keyId}.p8\"\n");
            script.Append(MacBuildShell.RemoteFile("\"$TB_TMP/key.p8\"", key.Data));
            script.Append($"w() {{ printf 'ASC_KEY_ID=%s\\nASC_ISSUER_ID=%s\\nASC_KEY_PATH=\"%s\"\\n' '{keyId}' '{issuer}' \"$1\" > \"$2\"; }}\n");
            script.Append("w \"$TB_TMP/key.p8\" \"$TB_TMP/asc.env.check\"; w \"$K\" \"$TB_TMP/asc.env\"\n");
            // 스토어가 받아 주는 키만 남긴다. 확인 전에는 쓰던 키를 건드리지 않고, 바꾼 뒤에는 옛 키 파일을 지운다.
            script.Append($"/bin/zsh {bin}/keys.sh check-asc \"$TB_TMP/asc.env.check\" || exit 1\n");
            script.Append("mv -f \"$TB_TMP/key.p8\" \"$K\"; mv -f \"$TB_TMP/asc.env\" \"$D/asc.env\"\n");
            script.Append("for f in \"$D\"/AuthKey_*.p8(N); do [[ \"$f\" == \"$K\" ]] || rm -f \"$f\"; done\n");
            await MacBuildScripts.RunAsync(script.ToString(), 60_000);
            return null;
        }

        private static async Task<string> SendCertificateAsync(MacBuildTrueOne.Key key, string game)
        {
            if (key.Data.Length == 0 || key.Data.Length > 200_000)
                throw new MacBuildException("트루원에 보관한 파일이 인증서 파일이 아닙니다.");

            var bin = await MacBuildScripts.PrepareAsync();
            var script = new StringBuilder(MacBuildShell.RemoteFile("\"$TB_TMP/c.p12\"", key.Data));
            script.Append(MacBuildShell.RemoteFile("\"$TB_TMP/pw\"", new UTF8Encoding(false).GetBytes(key.Secret("password"))));
            script.Append($"/bin/zsh {bin}/keys.sh import-cert \"$TB_TMP/c.p12\" \"$TB_TMP/pw\"\n");
            await MacBuildScripts.RunAsync(script.ToString(), 60_000);
            return null;
        }

        private static async Task<string> SendPlayAsync(MacBuildTrueOne.Key key, string game)
        {
            JObject json;
            try
            {
                json = JObject.Parse(Encoding.UTF8.GetString(key.Data));
            }
            catch (Exception)
            {
                throw new MacBuildException("트루원에 보관한 .json 파일을 읽지 못했습니다.");
            }
            if ((string)json["type"] != "service_account" || json["client_email"] == null || json["private_key"] == null)
                throw new MacBuildException("트루원에 보관한 파일이 서비스 계정 키가 아닙니다.");

            var bin = await MacBuildScripts.PrepareAsync();
            var script = new StringBuilder($"set -e; umask 077; D=\"$HOME/.truebase/keys/{game}\"; mkdir -p \"$D\"\n");
            script.Append(MacBuildShell.RemoteFile("\"$TB_TMP/play.json\"", key.Data));
            script.Append($"PLAY_KEY=\"$TB_TMP/play.json\" /bin/zsh {bin}/play.sh check || exit 1\n");
            script.Append("mv -f \"$TB_TMP/play.json\" \"$D/play.json\"\n");
            await MacBuildScripts.RunAsync(script.ToString(), 60_000);
            return null;
        }

        private static async Task<string> SendSigningAsync(MacBuildTrueOne.Key key, string game)
        {
            var keystorePass = key.Secret("password");
            if (keystorePass.Length == 0)
                throw new MacBuildException("트루원 인증키에 키스토어 비밀번호가 없습니다. 트루원에서 교체하며 넣은 뒤 다시 가져오세요.");
            var aliasPass = key.Secret("aliasPassword");
            var json = JsonConvert.SerializeObject(new Dictionary<string, string>
            {
                ["keystorePass"] = keystorePass,
                ["aliasPass"] = aliasPass.Length > 0 ? aliasPass : keystorePass,
                ["keystorePath"] = "__KEYSTORE__",
            }) + "\n";

            // 비밀번호는 명령줄에 싣지 않고 표준 입력으로 보낸다(맥의 프로세스 목록에 보이지 않게).
            // 새 키스토어는 유니티에 든 keytool 로 열어 본 뒤에만 바꾼다 — 비밀번호 오타로 멀쩡한 서명을 잃지 않게. 옛 것은 .prev 로 남긴다.
            var script = new StringBuilder("set -e; umask 077; D=\"$HOME/.truebase/signing\"; mkdir -p \"$D\"\n");
            script.Append($"G=\"$D/{game}\"\n");
            script.Append(MacBuildShell.RemoteFile("\"$TB_TMP/keystore\"", key.Data));
            script.Append(MacBuildShell.RemoteFile("\"$TB_TMP/json.tmp\"", new UTF8Encoding(false).GetBytes(json)));
            script.Append(MacBuildShell.RemoteFile("\"$TB_TMP/pass\"", new UTF8Encoding(false).GetBytes(keystorePass)));
            script.Append("KT=( /Applications/Unity/Hub/Editor/*/PlaybackEngines/AndroidPlayer/OpenJDK/bin/keytool(N) )\n");
            script.Append("if (( ${#KT} )); then\n");
            script.Append("  TB_PASS=$(cat \"$TB_TMP/pass\"); export TB_PASS\n");
            script.Append("  \"${KT[1]}\" -list -keystore \"$TB_TMP/keystore\" -storepass:env TB_PASS >/dev/null 2>&1 || { echo \"== 키스토어 비밀번호가 맞지 않거나 키스토어 파일이 아닙니다.\"; exit 1; }\n");
            script.Append("else\n");
            script.Append("  echo \"== 맥에 유니티 Android 모듈이 없어 비밀번호를 확인하지 못했습니다.\"\n");
            script.Append("fi\n");
            script.Append("for e in keystore json; do [[ -f \"$G.$e\" ]] && cp -p \"$G.$e\" \"$G.$e.prev\"; done; true\n");
            script.Append("sed \"s|__KEYSTORE__|$G.keystore|\" \"$TB_TMP/json.tmp\" > \"$TB_TMP/json\"\n");
            script.Append("mv -f \"$TB_TMP/keystore\" \"$G.keystore\"; mv -f \"$TB_TMP/json\" \"$G.json\"\n");
            var notes = await MacBuildScripts.RunAsync(script.ToString(), 60_000);

            // 빌드는 Player Settings 의 별칭으로 서명한다. 다르면 빌드 끝에 가서야 실패한다.
            var alias = key.Field("alias");
            var used = PlayerSettings.Android.keyaliasName;
            var warnings = alias.Length == 0 || alias == used
                ? notes
                : notes.Append($"키스토어의 별칭은 {alias}인데 Player Settings에는 {(string.IsNullOrEmpty(used) ? "별칭이 없습니다" : used + "로 되어 있습니다")}. Player Settings를 맞춰 주세요.").ToArray();
            return string.Join("\n", warnings);
        }
    }
}
