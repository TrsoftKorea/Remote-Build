using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>
    /// Remote Build 창 설정 탭의 「게임 전용 빌드 함수」. 값은 <c>ProjectSettings/TrueBaseMacBuild.json</c> 에 두고 커밋한다 —
    /// 원격 빌드 명령이 빌드하는 커밋의 이 파일을 읽어, 빈 칸은 기본 빌드 함수를 쓴다.
    /// </summary>
    internal static class MacBuildProjectSection
    {
        public const string ConfigPath = "ProjectSettings/TrueBaseMacBuild.json";

        private static readonly Regex MethodPattern = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)+$");
        private static readonly Regex GamePattern = new Regex(@"^[A-Za-z0-9_-][A-Za-z0-9._-]*$");

        [Serializable]
        private class Config
        {
            public string iosMethod = "";
            public string androidMethod = "";
            // 창에서는 묻지 않는다(맥이 Player Settings·인증서에서 읽는다). 파일에 적어 둔 게임의 값은 지우지 않는다.
            public string appleTeam = "";
        }

        private static Config _config;
        private static bool _show;

        public static void Draw()
        {
            _config ??= Load();
            var custom = _config.iosMethod.Length > 0 || _config.androidMethod.Length > 0;
            _show = MacBuildUi.CardHeader("게임 전용 빌드 함수", _show, custom ? "사용" : "사용 안 함");
            if (!_show)
                return;

            MacBuildUi.Message("빌드 전에 게임만의 준비가 필요할 때만 넣습니다.");
            MacBuildUi.Gap();

            EditorGUI.BeginChangeCheck();
            var ios = EditorGUILayout.TextField("iOS", _config.iosMethod).Trim();
            MethodHint(ios);
            var android = EditorGUILayout.TextField("Android", _config.androidMethod).Trim();
            MethodHint(android);

            if (EditorGUI.EndChangeCheck())
            {
                _config.iosMethod = ios;
                _config.androidMethod = android;
                if (Valid(ios) && Valid(android))
                    Save(_config);
            }
            MacBuildUi.Message("바꾼 값은 커밋해야 원격 빌드에 들어갑니다.");
        }

        private static void MethodHint(string value) =>
            MacBuildUi.FieldNote(Valid(value), "네임스페이스.클래스.함수 형식의 정적 함수 이름", "네임스페이스.클래스.함수 형식이 아닙니다");

        private static bool Valid(string value) => value.Length == 0 || MethodPattern.IsMatch(value);

        private static Config Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                    return JsonUtility.FromJson<Config>(File.ReadAllText(ConfigPath)) ?? new Config();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Remote Build] {ConfigPath} 를 읽지 못했습니다: {e.Message}");
            }
            return new Config();
        }

        // 빈 값뿐이면 파일을 지운다 — 기본값만 쓰는 게임에 빈 파일이 남지 않게.
        private static void Save(Config config)
        {
            if (config.iosMethod.Length == 0 && config.androidMethod.Length == 0 && config.appleTeam.Length == 0)
            {
                if (File.Exists(ConfigPath))
                    File.Delete(ConfigPath);
                return;
            }
            File.WriteAllText(ConfigPath, JsonUtility.ToJson(config, true) + "\n", new UTF8Encoding(false));
        }

        // 원격 빌드 명령은 저장소 주소의 마지막 이름으로 게임 폴더·서명 파일을 찾는다.
        internal static async Task<string> GameNameAsync()
        {
            var root = Directory.GetParent(Application.dataPath)!.FullName;
            var output = new StringBuilder();
            var code = await MacBuildShell.RunAsync(MacBuildShell.Git, "remote get-url origin", line => output.AppendLine(line), CancellationToken.None, root);
            var url = output.ToString().Trim().TrimEnd('/');
            if (code != 0 || url.Length == 0)
                throw new MacBuildException("이 프로젝트의 깃허브 주소(origin)를 읽지 못했습니다.");
            var game = url.Substring(url.LastIndexOfAny(new[] { '/', ':' }) + 1);
            if (game.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                game = game.Substring(0, game.Length - 4);
            if (!GamePattern.IsMatch(game))
                throw new MacBuildException($"저장소 이름에 쓸 수 없는 글자가 있습니다: {game}");
            return game;
        }
    }
}
