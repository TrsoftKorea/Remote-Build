using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>
    /// Remote Build 창의 「업로드 키」. 스토어에 올리는 키를 이 게임 몫으로 맥에 보낸다
    /// (<c>~/.truebase/keys/&lt;저장소 이름&gt;/</c> — 없으면 맥 기본 키). 서명 인증서는 맥의 빌드 키체인 하나에 모인다.
    /// 보내면 맥이 그 키로 스토어에 로그인해 보고, 안 되면 저장하지 않는다.
    /// </summary>
    internal static class MacBuildKeysSection
    {
        private static readonly Regex KeyIdPattern = new Regex(@"^[A-Z0-9]{10}$");
        private static readonly Regex IssuerPattern = new Regex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");
        private static readonly Regex TeamPattern = new Regex(@"^[A-Z0-9]{10}$");
        private static readonly Regex KeyFileName = new Regex(@"AuthKey_([A-Z0-9]{10})\.p8$");

        private static bool _show;
        private static bool _busy;
        private static string[][] _status;
        private static string _message;
        private static bool _messageOk;
        // 결과는 누른 버튼 바로 아래에 보인다. 카드가 길어 한곳에 모으면 화면 밖일 수 있다.
        private static Func<string, Task> _messageOf;

        private static string _p8Path = "";
        private static string _keyId = "";
        private static string _issuer = "";
        private static string _team = "";
        private static string _p12Path = "";
        private static string _p12Pass = "";
        private static string _playPath = "";

        public static void Draw()
        {
            _show = MacBuildUi.CardHeader("업로드 키", _show);
            if (!_show)
                return;

            using (new EditorGUI.DisabledScope(_busy || !MacBuildSettings.IsConfigured))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.PrefixLabel("맥에 있는 키");
                    if (MacBuildUi.Button(_busy ? "확인 중…" : "확인"))
                        _ = Run(LoadStatusAsync);
                    GUILayout.FlexibleSpace();
                }
                if (_status != null)
                    foreach (var row in _status)
                        EditorGUILayout.LabelField(row[0], row[1], EditorStyles.wordWrappedLabel);
                Result(LoadStatusAsync);

                MacBuildUi.Group("App Store Connect API 키");
                if (MacBuildUi.FileField(".p8 파일", ref _p8Path, "p8"))
                {
                    var match = KeyFileName.Match(_p8Path);
                    if (match.Success)
                        _keyId = match.Groups[1].Value;
                }
                EditorHint.Draw("App Store Connect › 사용자 및 액세스 › 통합 › App Store Connect API 에서 받은 AuthKey_ 로 시작하는 파일. 역할은 앱 관리 이상");
                MacBuildUi.Gap();
                _keyId = EditorGUILayout.TextField("키 ID", _keyId).Trim();
                Hint(_keyId, KeyIdPattern, "영문 대문자와 숫자 10자리. 파일 이름의 AuthKey_ 뒤 글자", "영문 대문자와 숫자 10자리가 아닙니다");
                _issuer = EditorGUILayout.TextField("Issuer ID", _issuer).Trim();
                Hint(_issuer, IssuerPattern, "같은 화면 키 목록 위의 Issuer ID. 8-4-4-4-12 자리 형식", "8-4-4-4-12 자리 형식이 아닙니다");
                _team = EditorGUILayout.TextField("Apple 팀 ID", _team).Trim();
                Hint(_team, TeamPattern, "이 키로 올리는 앱의 팀. Apple 개발자 계정 › 멤버십의 영문 대문자와 숫자 10자리. 게임 빌드 설정의 팀이 먼저",
                    "영문 대문자와 숫자 10자리가 아닙니다");
                SendButton(File.Exists(_p8Path) && KeyIdPattern.IsMatch(_keyId) && IssuerPattern.IsMatch(_issuer) && Valid(_team, TeamPattern),
                    SendAscAsync);

                MacBuildUi.Group("Apple 배포 인증서");
                MacBuildUi.FileField(".p12 파일", ref _p12Path, "p12");
                EditorHint.Draw("키체인 접근에서 Apple Distribution 인증서를 개인 키와 함께 내보낸 파일. 맥의 모든 게임이 함께 씀");
                MacBuildUi.Gap();
                _p12Pass = EditorGUILayout.PasswordField(".p12 비밀번호", _p12Pass);
                EditorHint.Draw(".p12 를 내보낼 때 정한 비밀번호. 이 PC 에는 저장하지 않습니다");
                MacBuildUi.Gap();
                SendButton(File.Exists(_p12Path), SendCertificateAsync);

                MacBuildUi.Group("Google Play 서비스 계정");
                MacBuildUi.FileField(".json 파일", ref _playPath, "json");
                EditorHint.Draw("Google Cloud 콘솔에서 받은 서비스 계정 키. Play Console › 사용자 및 권한에서 이 계정에 출시 권한 필요");
                MacBuildUi.Gap();
                SendButton(File.Exists(_playPath), SendPlayAsync);
            }
        }

        private static void Hint(string value, Regex pattern, string hint, string error) =>
            MacBuildUi.FieldNote(Valid(value, pattern), hint, error);

        private static bool Valid(string value, Regex pattern) => value.Length == 0 || pattern.IsMatch(value);

        private static void SendButton(bool ready, Func<string, Task> send)
        {
            if (MacBuildUi.RightButton(_busy ? "보내는 중…" : "맥에 등록", ready))
                _ = Run(send);
            Result(send);
        }

        private static void Result(Func<string, Task> work)
        {
            if (_messageOf == work)
                MacBuildUi.Message(_message, _messageOk ? MacBuildTone.Good : MacBuildTone.Error);
        }

        private static async Task Run(Func<string, Task> work)
        {
            _busy = true;
            _message = null;
            _messageOf = work;
            try
            {
                await work(await MacBuildProjectSection.GameNameAsync());
            }
            catch (Exception e)
            {
                _messageOk = false;
                _message = (work == LoadStatusAsync ? "확인하지 못했습니다. " : "등록하지 못했습니다. ") + e.Message;
            }
            finally
            {
                _busy = false;
                InternalEditorUtility.RepaintAllViews();
            }
        }

        private static void Done(string game, string[] notes)
        {
            _messageOk = true;
            _message = $"맥에 등록했습니다. {game} 의 다음 빌드부터 씁니다." + (notes.Length > 0 ? "\n" + string.Join("\n", notes) : "");
            _status = null;
        }

        private static async Task LoadStatusAsync(string game)
        {
            var bin = await MacBuildScripts.PrepareAsync();
            var (code, lines) = await MacBuildShell.RunRemoteScriptAsync($"/bin/zsh {bin}/keys.sh status {game}\n", 60_000);
            if (code != 0)
                throw new MacBuildException(string.Join(" ", lines));
            _status = lines.Select(l => l.Split('\t')).Where(p => p.Length == 2).ToArray();
            if (_status.Length == 0)
                throw new MacBuildException("맥에서 키 상태를 읽지 못했습니다. " + string.Join(" ", lines));
        }

        private static async Task SendAscAsync(string game)
        {
            var key = File.ReadAllBytes(_p8Path);
            if (key.Length > 10_000 || !Encoding.ASCII.GetString(key).Contains("BEGIN PRIVATE KEY"))
                throw new MacBuildException(".p8 파일이 App Store Connect API 키가 아닙니다.");

            var bin = await MacBuildScripts.PrepareAsync();
            var script = new StringBuilder($"set -e; umask 077; D=\"$HOME/.truebase/keys/{game}\"; mkdir -p \"$D\"; K=\"$D/AuthKey_{_keyId}.p8\"\n");
            script.Append("trap 'rm -f \"$K.new\" \"$D/asc.env.new\" \"$D/asc.env.check\"' EXIT\n");
            script.Append(MacBuildShell.RemoteFile("\"$K.new\"", key));
            script.Append($"w() {{ printf 'ASC_KEY_ID=%s\\nASC_ISSUER_ID=%s\\nASC_KEY_PATH=\"%s\"\\nASC_TEAM_ID=%s\\n' '{_keyId}' '{_issuer}' \"$1\" '{_team}' > \"$2\"; }}\n");
            script.Append("w \"$K.new\" \"$D/asc.env.check\"; w \"$K\" \"$D/asc.env.new\"\n");
            // 스토어가 받아 주는 키만 남긴다. 확인 전에는 쓰던 키를 건드리지 않고, 바꾼 뒤에는 옛 키 파일을 지운다.
            script.Append($"/bin/zsh {bin}/keys.sh check-asc \"$D/asc.env.check\" || exit 1\n");
            script.Append("mv -f \"$K.new\" \"$K\"; mv -f \"$D/asc.env.new\" \"$D/asc.env\"\n");
            script.Append("for f in \"$D\"/AuthKey_*.p8(N); do [[ \"$f\" == \"$K\" ]] || rm -f \"$f\"; done\n");
            Done(game, await MacBuildScripts.RunAsync(script.ToString(), 60_000));
        }

        private static async Task SendCertificateAsync(string game)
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
            Done(game, notes);
        }

        private static async Task SendPlayAsync(string game)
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
            Done(game, await MacBuildScripts.RunAsync(script.ToString(), 60_000));
        }
    }
}
