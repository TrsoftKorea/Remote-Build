using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>
    /// 빌드 전체에서 지금 어디인지. 맥 명령이 알리는 단계(<c>@@step</c>)와 지난 빌드에서 단계마다 걸린 시간으로 어림한다.
    /// 스레드를 지키지 않는다. <see cref="MacBuildJob"/> 이 자기 잠금 안에서 부른다.
    /// </summary>
    internal sealed class MacBuildProgress
    {
        private sealed class Step
        {
            public string Key;
            public string Name;
            public double Expected;
            public bool Recorded;
            public double Actual = -1;
        }

        // 지난 기록이 없을 때의 어림값(초). 맥의 DefenceR 빌드 기록에서 유니티 빌드는 iOS 1~2분·Android 1.5~12분, 앱 만들기는 5~6분이었다(2026-12).
        // 업로드는 재지 않은 값이다. 한 번 빌드하면 그 프로젝트의 실제 시간으로 바뀐다.
        private static readonly (string Key, string Name, double Seconds)[] IosSteps =
        {
            ("prepare", "준비", 20), ("unity", "유니티 빌드", 90), ("archive", "앱 만들기", 320), ("export", "내보내기", 50), ("upload", "업로드", 60),
        };

        private static readonly (string Key, string Name, double Seconds)[] AndroidSteps =
        {
            ("prepare", "준비", 20), ("unity", "유니티 빌드", 300), ("upload", "업로드", 60),
        };

        private readonly string _recordKey;
        private readonly List<Step> _steps;
        private int _index;
        private double _spent;
        private DateTime _since;
        private string _waiting;

        /// <summary>메인 스레드에서만 — 지난 기록을 읽는다.</summary>
        public MacBuildProgress(MacBuildOptions options, DateTime now)
        {
            var ios = options.Platform == MacBuildPlatform.Ios;
            _recordKey = "TrueBase.MacBuild.StepTimes." + (ios ? "ios" : options.Store == MacBuildStore.Google ? "google" : "onestore");
            var past = Read(_recordKey);
            _steps = (ios ? IosSteps : AndroidSteps)
                .Where(s => s.Key == "upload" ? options.Upload : options.File == null)
                .Select(s =>
                {
                    var recorded = past.TryGetValue(s.Key, out var seconds);
                    return new Step { Key = s.Key, Name = s.Name, Expected = recorded ? seconds : s.Seconds, Recorded = recorded };
                }).ToList();
            _since = now;
        }

        public int Count => _steps.Count;
        public int Number => _index + 1;

        /// <summary>지금 단계의 이름.</summary>
        public string Name => _steps[_index].Name;

        /// <summary>빌드가 나아가지 않고 기다리는 까닭. 기다리지 않으면 null.</summary>
        public string Waiting => _waiting;

        /// <summary>맥이 알린 단계로 옮긴다. 모르는 단계는 흘린다 — 맥 명령이 이 창보다 새 것일 수 있다.</summary>
        public void Enter(string key, DateTime now)
        {
            if (key == "wait" || key == "install")
            {
                Pause(key == "wait" ? "다른 빌드를 기다리는 중" : "맥에 유니티를 설치하는 중", now);
                return;
            }

            var next = _steps.FindIndex(s => s.Key == key);
            if (next < _index)
                return;
            Pause(null, now);
            if (next == _index)
                return;
            _steps[_index].Actual = _spent;
            _index = next;
            _spent = 0;
        }

        private void Pause(string waiting, DateTime now)
        {
            _spent = Spent(now);
            _since = now;
            _waiting = waiting;
        }

        private double Spent(DateTime now) => _waiting != null ? _spent : _spent + Math.Max(0, (now - _since).TotalSeconds);

        /// <summary>전체에서 끝난 만큼(0~1). 지난번보다 오래 걸리는 단계는 끝에 닿지 않고 느리게 찬다.</summary>
        public float Fraction(DateTime now)
        {
            var total = _steps.Sum(s => s.Expected);
            var done = _steps.Take(_index).Sum(s => s.Expected);
            var step = _steps[_index].Expected;
            var part = Spent(now) / step;
            if (part > 0.9)
                part = 0.9 + 0.1 * (1 - Math.Exp(0.9 - part));
            return (float)Math.Min(0.99, (done + part * step) / total);
        }

        /// <summary>남은 시간. 지난 기록이 없거나, 기다리는 중이거나, 지난번보다 오래 걸리고 있으면 null.</summary>
        public TimeSpan? Remaining(DateTime now)
        {
            var rest = _steps.Skip(_index).ToList();
            var left = rest[0].Expected - Spent(now);
            if (_waiting != null || left <= 0 || rest.Any(s => !s.Recorded))
                return null;
            return TimeSpan.FromSeconds(left + rest.Skip(1).Sum(s => s.Expected));
        }

        /// <summary>끝난 단계의 시간을 다음 빌드의 어림에 쓰게 남긴다. 메인 스레드에서만.</summary>
        public void Save(bool succeeded, DateTime now)
        {
            if (succeeded && _index == _steps.Count - 1)
                _steps[_index].Actual = Spent(now);
            var times = Read(_recordKey);
            foreach (var step in _steps.Where(s => s.Actual >= 0))
                times[step.Key] = Math.Max(1, step.Actual);
            if (times.Count > 0)
                EditorUserSettings.SetConfigValue(_recordKey, string.Join(";", times.Select(t => t.Key + "=" + t.Value.ToString("0", CultureInfo.InvariantCulture))));
        }

        private static Dictionary<string, double> Read(string key)
        {
            var times = new Dictionary<string, double>();
            foreach (var pair in (EditorUserSettings.GetConfigValue(key) ?? "").Split(';'))
            {
                var at = pair.IndexOf('=');
                if (at > 0 && double.TryParse(pair.Substring(at + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                    times[pair.Substring(0, at)] = seconds;
            }
            return times;
        }
    }
}
