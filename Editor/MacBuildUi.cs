using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace TrueBase.Editor.MacBuild
{
    internal enum MacBuildTone
    {
        Neutral,
        Good,
        Warning,
        Error,
    }

    /// <summary>원격 빌드 창의 공용 부품. 색·여백·글자 크기는 여기서만 정한다.</summary>
    internal static class MacBuildUi
    {
        public const float LabelWidth = 128;

        private static GUIStyle _page, _card, _title, _group, _summary, _status, _detail, _primary, _log;
        private static readonly Dictionary<(GUIStyle Style, MacBuildTone Tone, bool Dark), GUIStyle> _toned =
            new Dictionary<(GUIStyle, MacBuildTone, bool), GUIStyle>();

        private static GUIStyle Page => _page ??= new GUIStyle { padding = new RectOffset(10, 10, 10, 10) };

        private static GUIStyle CardStyle => _card ??= new GUIStyle(EditorStyles.helpBox)
        {
            padding = new RectOffset(12, 12, 10, 12),
            margin = new RectOffset(0, 0, 0, 10),
        };

        // 굵은 글씨는 쓰지 않는다 — 유니티 에디터가 한글을 글자마다 다른 굵기로 그린다. 크기로 가른다.
        private static GUIStyle Title => _title ??= new GUIStyle(EditorStyles.label) { fontSize = 14 };
        private static GUIStyle GroupTitle => _group ??= new GUIStyle(EditorStyles.label) { fontSize = 13 };
        private static GUIStyle Summary => _summary ??= new GUIStyle(EditorStyles.label) { alignment = TextAnchor.MiddleRight };
        private static GUIStyle Status => _status ??= new GUIStyle(EditorStyles.label) { fontSize = 13, clipping = TextClipping.Clip };
        private static GUIStyle Detail => _detail ??= new GUIStyle(EditorStyles.miniLabel) { clipping = TextClipping.Clip };
        private static GUIStyle Primary => _primary ??= new GUIStyle(GUI.skin.button) { fontSize = 14 };

        public static GUIStyle Log => _log ??= new GUIStyle(EditorStyles.wordWrappedMiniLabel) { padding = new RectOffset(4, 4, 4, 4) };

        public static IDisposable PageScope(params GUILayoutOption[] options) => new EditorGUILayout.VerticalScope(Page, options);

        public static IDisposable Card() => new EditorGUILayout.VerticalScope(CardStyle);

        private static Color ToneColor(MacBuildTone tone, bool dark)
        {
            switch (tone)
            {
                case MacBuildTone.Good: return dark ? new Color(0.36f, 0.80f, 0.47f) : new Color(0.08f, 0.43f, 0.18f);
                case MacBuildTone.Warning: return dark ? new Color(0.96f, 0.74f, 0.28f) : new Color(0.50f, 0.30f, 0.00f);
                default: return dark ? new Color(1.00f, 0.48f, 0.44f) : new Color(0.68f, 0.10f, 0.08f);
            }
        }

        private static GUIStyle Toned(GUIStyle style, MacBuildTone tone)
        {
            if (tone == MacBuildTone.Neutral)
                return style;
            var key = (style, tone, EditorGUIUtility.isProSkin);
            if (_toned.TryGetValue(key, out var made))
                return made;
            made = new GUIStyle(style);
            var color = ToneColor(tone, key.isProSkin);
            made.normal.textColor = color;
            made.hover.textColor = color;
            made.focused.textColor = color;
            made.active.textColor = color;
            _toned[key] = made;
            return made;
        }

        /// <summary>접었다 펴는 카드의 머리 줄. 오른쪽에 접은 채로도 보이는 상태를 적는다.</summary>
        public static bool CardHeader(string title, bool open, string summary = null, MacBuildTone tone = MacBuildTone.Neutral)
        {
            var rect = EditorGUILayout.GetControlRect(false, 20);
            if (Event.current.type == EventType.Repaint)
                EditorStyles.foldout.Draw(new Rect(rect.x, rect.y + 2, 14, 16), false, false, open, false);
            GUI.Label(new Rect(rect.x + 16, rect.y, rect.width - 16, rect.height), title, Title);
            if (!string.IsNullOrEmpty(summary))
                GUI.Label(rect, summary, Toned(Summary, tone));

            // 잠긴 동안에도 펼쳐 볼 수는 있어야 한다.
            var enabled = GUI.enabled;
            GUI.enabled = true;
            EditorGUIUtility.AddCursorRect(rect, MouseCursor.Link);
            if (GUI.Button(rect, GUIContent.none, GUIStyle.none))
            {
                open = !open;
                GUI.FocusControl(null);
            }
            GUI.enabled = enabled;

            if (open)
                Gap();
            return open;
        }

        public static void Heading(string title) => GUILayout.Label(title, GroupTitle, GUILayout.Height(22));

        /// <summary>
        /// 띄어쓰기에서만 줄을 바꾼 글. 에디터는 한글을 단어 중간에서 끊으므로 들어갈 폭을 재서 줄을 미리 나눈다.
        /// </summary>
        /// <param name="indent">카드 안쪽 왼쪽 끝에서 글이 시작하는 곳까지.</param>
        public static string KeepWords(string text, GUIStyle style, float indent = 0)
        {
            // 창 여백 10, 카드 여백 12 가 양쪽에 있고 세로 스크롤 막대가 생길 수 있다.
            var width = EditorGUIUtility.currentViewWidth - 2 * (10 + 12) - 20 - indent;
            var result = new StringBuilder();
            foreach (var paragraph in text.Split('\n'))
            {
                if (result.Length > 0)
                    result.Append('\n');
                var line = "";
                foreach (var word in paragraph.Split(' '))
                {
                    var next = line.Length == 0 ? word : line + " " + word;
                    if (line.Length > 0 && style.CalcSize(new GUIContent(next)).x > width)
                    {
                        result.Append(line).Append('\n');
                        next = word;
                    }
                    line = next;
                }
                result.Append(line);
            }
            return result.ToString();
        }

        public static void Separator()
        {
            EditorGUILayout.Space(8);
            var rect = EditorGUILayout.GetControlRect(false, 1);
            EditorGUI.DrawRect(rect, EditorGUIUtility.isProSkin ? new Color(1, 1, 1, 0.10f) : new Color(0, 0, 0, 0.15f));
            EditorGUILayout.Space(8);
        }

        /// <summary>항목 사이 간격.</summary>
        public static void Gap() => EditorGUILayout.Space(6);

        /// <summary>두셋 중 하나를 고르는 칸. 고를 수 있는 것이 모두 보인다.</summary>
        public static int Choice(string label, int index, string[] names)
        {
            var rect = EditorGUILayout.GetControlRect(false, 24);
            var field = EditorGUI.PrefixLabel(new Rect(rect.x, rect.y + 3, rect.width, 18), new GUIContent(label));
            var picked = GUI.Toolbar(new Rect(field.x, rect.y, field.width, rect.height), index, names);
            Gap();
            return picked;
        }

        /// <summary>창 위쪽에서 화면을 바꾸는 탭.</summary>
        public static int Tabs(int index, string[] names)
        {
            var picked = GUILayout.Toolbar(index, names, GUILayout.Height(24));
            EditorGUILayout.Space(10);
            return picked;
        }

        /// <summary>목록 한 줄의 이름. 오른쪽 끝에 상태나 버튼이 온다.</summary>
        public static void RowTitle(string text) =>
            GUILayout.Label(new GUIContent(text, text), Status, GUILayout.Height(22), GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));

        /// <summary>목록 한 줄의 오른쪽 끝 상태.</summary>
        public static void RowState(string text, MacBuildTone tone) =>
            GUILayout.Label(text, Toned(Summary, tone), GUILayout.Height(22), GUILayout.ExpandWidth(false));

        /// <summary>목록 한 줄 아래의 작은 글. 넘치면 자른다. 다 보려면 마우스를 올린다.</summary>
        public static void RowDetail(string text) =>
            GUILayout.Label(new GUIContent(text, text), Detail, GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));

        /// <summary>목록을 펼쳐 고르는 칸. 눌렸으면 true 와 목록을 띄울 자리.</summary>
        public static bool Dropdown(string label, string value, out Rect field)
        {
            field = EditorGUI.PrefixLabel(EditorGUILayout.GetControlRect(false, 22), new GUIContent(label));
            field = new Rect(field.x, field.y + 2, field.width, EditorGUIUtility.singleLineHeight);
            return EditorGUI.DropdownButton(field, new GUIContent(value, value), FocusType.Keyboard);
        }

        /// <summary>점과 글자로 상태를 보인다. 기다리는 중이면 점 대신 도는 표시.</summary>
        public static void StatusLabel(string text, MacBuildTone tone, bool busy = false)
        {
            var mark = GUILayoutUtility.GetRect(16, 22, GUILayout.Width(16));
            if (busy)
            {
                var frame = (int)(EditorApplication.timeSinceStartup * 10) % 12;
                GUI.Label(new Rect(mark.x, mark.y + 3, 16, 16), EditorGUIUtility.IconContent("WaitSpin" + frame.ToString("00")), GUIStyle.none);
            }
            else
            {
                GUI.Label(new Rect(mark.x, mark.y, 16, 22), "●", Toned(EditorStyles.label, tone));
            }
            // 남은 폭을 다 쓰고 넘치면 자른다. 다 보려면 마우스를 올린다.
            GUILayout.Label(new GUIContent(text, text), Status, GUILayout.Height(22), GUILayout.MinWidth(0), GUILayout.ExpandWidth(true));
        }

        /// <summary>전체 진행 막대. 아래 줄 왼쪽에 단계, 오른쪽 끝에 퍼센트, 그 앞에 남은 시간.</summary>
        public static void ProgressRow(float fraction, string step, string percent, string remaining)
        {
            EditorGUILayout.Space(4);
            var bar = EditorGUILayout.GetControlRect(false, 8);
            var dark = EditorGUIUtility.isProSkin;
            EditorGUI.DrawRect(bar, dark ? new Color(1, 1, 1, 0.12f) : new Color(0, 0, 0, 0.14f));
            EditorGUI.DrawRect(new Rect(bar.x, bar.y, bar.width * Mathf.Clamp01(fraction), bar.height), dark ? new Color(0.30f, 0.58f, 0.95f) : new Color(0.16f, 0.45f, 0.85f));
            var row = EditorGUILayout.GetControlRect(false, 20);
            GUI.Label(row, step);
            GUI.Label(row, percent, Summary);
            if (!string.IsNullOrEmpty(remaining))
                GUI.Label(new Rect(row.x, row.y, row.width - 48, row.height), remaining, Summary);
        }

        /// <summary>상태 아래에 붙는 설명이나 까닭.</summary>
        public static void Message(string text, MacBuildTone tone = MacBuildTone.Neutral)
        {
            if (string.IsNullOrEmpty(text))
                return;
            var style = Toned(EditorStyles.wordWrappedLabel, tone);
            GUILayout.Label(KeepWords(text, style), style);
        }

        /// <summary>입력칸 아래 안내. 값의 꼴이 틀리면 같은 자리에 틀린 까닭을 빨갛게 보인다.</summary>
        public static void FieldNote(bool valid, string hint, string error)
        {
            EditorHint.Draw(valid ? hint : error, valid ? null : Toned(EditorHint.Style, MacBuildTone.Error));
            Gap();
        }

        /// <summary>이름과 오른쪽 끝의 상태 한 줄.</summary>
        public static void StateRow(string name, string state, MacBuildTone tone)
        {
            var rect = EditorGUILayout.GetControlRect(false, 20);
            GUI.Label(rect, name);
            GUI.Label(rect, state, Toned(Summary, tone));
        }

        public static bool Button(string text, bool enabled = true)
        {
            using (new EditorGUI.DisabledScope(!enabled))
                return GUILayout.Button(text, GUILayout.MinWidth(84), GUILayout.Height(22), GUILayout.ExpandWidth(false));
        }

        /// <summary>오른쪽 끝에 두는 버튼 하나.</summary>
        public static bool RightButton(string text, bool enabled = true)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                return Button(text, enabled);
            }
        }

        /// <summary>창에서 가장 중요한 버튼. 칸 전체 폭.</summary>
        public static bool PrimaryButton(string text, bool enabled)
        {
            var old = GUI.backgroundColor;
            if (enabled && GUI.enabled)
                GUI.backgroundColor = EditorGUIUtility.isProSkin ? new Color(0.45f, 0.80f, 1.60f) : new Color(0.62f, 0.82f, 1f);
            using (new EditorGUI.DisabledScope(!enabled))
            {
                var clicked = GUILayout.Button(text, Primary, GUILayout.Height(34));
                GUI.backgroundColor = old;
                return clicked;
            }
        }
    }
}
