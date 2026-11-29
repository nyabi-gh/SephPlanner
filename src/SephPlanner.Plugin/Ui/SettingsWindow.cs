using System;
using System.Collections.Generic;
using System.Linq;
using SephPlanner.Plugin.Host;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static SephPlanner.Core.Text.Localization;

namespace SephPlanner.Plugin.Ui
{
    /// <summary>
    /// 설정 한 줄. 고를 것이 정해진 값 하나이고, 그 값이 무슨 뜻인지는 창이 알 필요가 없다.
    /// </summary>
    internal sealed class OptionRow
    {
        public string Label;
        public string[] Choices;
        public Func<int> Read;
        public Action<int> Write;

        public Setting<Shortcut> ShortcutEntry;
        public Func<Shortcut> Shortcut;
        public Action<Shortcut> Bind;
        public Action Reset;
        public Func<string> Warning;
        public bool CannotUnbind;

        /// <summary>고를 값이 없는 줄은 아래 줄들을 묶는 소제목이다.</summary>
        public bool IsHeading => Choices == null && Shortcut == null;

        /// <summary>소제목 아래 한 단 더 작은 이름. 확장 모드 묶음에서 확장마다 하나씩 붙는다.</summary>
        public bool IsSubheading;

        /// <summary>바꾸면 확장 모드 묶음을 새로 받아 다시 그린다. 켜기를 끄면 아래 줄이 접히는 식이다.</summary>
        public bool Rebuilds;

        public static OptionRow Heading(string label) => new OptionRow { Label = label };

        public static OptionRow Subheading(string label) => new OptionRow { Label = label, IsSubheading = true };
    }

    /// <summary>
    /// 버튼 하나로 되는 일. 패드에는 F 키가 없어서, 단축키로만 되던 것들이 닿을 자리가
    /// 여기여야 한다(<see cref="SephPlanner.Plugin.PadShortcut"/>).
    /// </summary>
    internal sealed class ActionRow
    {
        public string Label;
        public Setting<Shortcut> Key;
        public Action Run;
    }

    /// <summary>표시 설정과 단축키를 고르는 창. 단축키로 열고 닫는다.</summary>
    internal sealed class SettingsWindow : PlannerWindow
    {
        private enum Tab { Display, Keys, Actions }

        private readonly Func<List<OptionRow>> _source;
        private readonly Func<List<OptionRow>> _extensions;
        private readonly Func<List<ActionRow>> _actions;
        private readonly List<Row> _rows = new List<Row>();
        private readonly List<Row> _extensionRows = new List<Row>();
        private RectTransform _extensionArea;
        private readonly List<(OptionRow Option, TextMeshProUGUI Value)> _keys =
            new List<(OptionRow, TextMeshProUGUI)>();
        private readonly ShortcutCapture<KeyCode> _capture =
            new ShortcutCapture<KeyCode>(IsModifier, KeyCode.Escape);
        private readonly List<(Tab Tab, TextMeshProUGUI Label)> _tabs =
            new List<(Tab, TextMeshProUGUI)>();
        private readonly List<(ActionRow Action, TextMeshProUGUI Label)> _actionButtons =
            new List<(ActionRow, TextMeshProUGUI)>();
        private readonly List<KeyCode> _held = new List<KeyCode>();
        private readonly List<KeyCode> _pressed = new List<KeyCode>();
        private KeyCode[] _supported;
        private OptionRow _selected;
        private CanvasGroup _controls;
        private GameObject _tabFocus;
        private GameObject _general;
        private GameObject _shortcuts;
        private GameObject _actionList;
        private GameObject _actionFocus;
        private TextMeshProUGUI _note;
        private LayoutElement _noteSize;
        private TextMeshProUGUI _cancel;
        private Tab _tab;
        private string _result = "";

        public SettingsWindow(
            Func<List<OptionRow>> source, Func<List<OptionRow>> extensions, Func<List<ActionRow>> actions)
        {
            _source = source;
            _extensions = extensions;
            _actions = actions;
        }

        protected override string Title => Tr("SephPlanner 설정");
        protected override float WidthRatio => 44f;

        /// <summary>
        /// 패드로 연 창은 동작 탭이 먼저다. 그 사람에게 이 창은 설정하는 곳이 아니라 F8 을
        /// 대신 눌러 주는 곳이라, 탭 줄을 지나 내려가야 닿으면 연 이유에서 한 칸 멀어진다.
        /// </summary>
        protected override GameObject DefaultFocus =>
            _tab == Tab.Actions && _actionFocus != null ? _actionFocus : _tabFocus;

        /// <summary>다음에 열 때 동작 탭을 펴 둔다. 패드로 여는 길이 여기로 들어온다.</summary>
        public void ShowActions()
        {
            if (_tab == Tab.Actions) return;

            _tab = Tab.Actions;
            if (_actionList != null) Show(Tab.Actions);
        }

        protected override void BuildBody(RectTransform content)
        {
            var controls = Widgets.Rect("Controls", content);
            Widgets.Column(controls, S(0.25f));
            _controls = controls.gameObject.AddComponent<CanvasGroup>();
            var tabs = Widgets.Rect("Tabs", controls);
            Widgets.Row(tabs, S(1f));
            _tabFocus = TabButton(tabs, Tr("일반 설정"), Tab.Display).gameObject;
            TabButton(tabs, Tr("단축키"), Tab.Keys);
            TabButton(tabs, Tr("바로 실행"), Tab.Actions);

            var general = Widgets.Rect("General", controls);
            Widgets.Column(general, S(0.25f));
            _general = general.gameObject;
            var shortcuts = Widgets.Rect("Shortcuts", controls);
            Widgets.Column(shortcuts, S(0.25f));
            _shortcuts = shortcuts.gameObject;
            foreach (var option in _source())
            {
                if (option.IsHeading)
                {
                    Heading(general, option);
                    continue;
                }
                if (option.Shortcut == null)
                {
                    _rows.Add(new Row(general, Skin, Base, option, _ => Refresh()));
                    continue;
                }
                var line = Widgets.Rect("Key_" + option.Label, shortcuts);
                Widgets.Row(line, S(0.3f));
                var label = Widgets.Label("Label", line, Skin, S(0.85f), NativeSkin.Text);
                label.text = option.Label;
                Widgets.Fixed(label.rectTransform, S(1.5f)).flexibleWidth = 1;
                var value = Button(line, "", 11.5f, () => BeginCapture(option));
                value.fontSize = S(0.8f);
                Button(line, Tr("해제"), 3.5f, () => Unbind(option));
                Button(line, Tr("기본값"), 4.5f, () => Change(option, option.Reset));
                _keys.Add((option, value));
            }
            _extensionArea = Widgets.Rect("Extensions", general);
            Widgets.Column(_extensionArea, S(0.25f));
            BuildExtensions();
            FitValueColumn();
            var actions = Widgets.Rect("Actions", controls);
            Widgets.Column(actions, S(0.25f));
            _actionList = actions.gameObject;
            _actionFocus = null;
            foreach (var action in _actions())
            {
                var button = Button(actions, action.Label, 0f, () => Run(action));
                _actionButtons.Add((action, button));
                _actionFocus ??= button.gameObject;
            }

            _note = Widgets.Paragraph("ShortcutNote", content, Skin, S(0.75f), NativeSkin.TextDim);
            _noteSize = Widgets.Fixed(_note.rectTransform, S(1.1f));
            var cancelRow = Widgets.Rect("CancelRow", content);
            Widgets.Row(cancelRow, 0f);
            _cancel = Button(cancelRow, Tr("지정 취소"), 8f, CancelCapture);
            var cancelButton = _cancel.GetComponent<Button>();
            cancelButton.navigation = new Navigation { mode = Navigation.Mode.None };
            Show(_tab);
        }

        private void Heading(RectTransform parent, OptionRow option)
        {
            var heading = Widgets.Label(
                "Heading_" + option.Label, parent, Skin, S(option.IsSubheading ? 0.85f : 0.75f),
                option.IsSubheading ? NativeSkin.TextBright : NativeSkin.Frame, TextAlignmentOptions.BottomLeft);
            heading.text = option.Label;
            Widgets.Fixed(heading.rectTransform, S(option.IsSubheading ? 1.3f : 1.1f));
        }

        /// <summary>
        /// "세부 조정" 다음의 확장 모드 묶음. 등록된 확장이 줄을 내놓을 때만 생긴다
        /// (<see cref="Core.Extensions.IPlanExtensionOptions"/>).
        /// </summary>
        private void BuildExtensions()
        {
            _extensionRows.Clear();
            foreach (var option in _extensions())
            {
                if (option.IsHeading)
                {
                    Heading(_extensionArea, option);
                    continue;
                }
                var position = _extensionRows.Count;
                _extensionRows.Add(new Row(
                    _extensionArea, Skin, Base, option,
                    delta =>
                    {
                        if (option.Rebuilds) RebuildExtensions(position, delta);
                        else Refresh();
                    }));
            }
        }

        /// <summary>
        /// 확장의 줄 하나가 바뀌었다. 줄을 새로 받아 묶음만 다시 짓는다 - 무엇이 보일지는 확장이 방금 바뀐 값을 보고
        /// 정한다. 누른 화살표는 사라지므로 같은 자리의 새 화살표로 초점을 옮긴다. 그러지 않으면 패드로는 다음 칸으로
        /// 갈 길이 끊긴다.
        /// </summary>
        private void RebuildExtensions(int position, int delta)
        {
            if (_extensionArea == null) return;

            foreach (Transform child in _extensionArea)
            {
                child.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(child.gameObject);
            }
            BuildExtensions();
            FitValueColumn();
            Refresh();

            if (_extensionRows.Count == 0 || EventSystem.current == null) return;
            var row = _extensionRows[Mathf.Min(position, _extensionRows.Count - 1)];
            EventSystem.current.SetSelectedGameObject(delta < 0 ? row.First : row.Last);
        }

        private TextMeshProUGUI Button(RectTransform parent, string text, float width, Action click)
        {
            var button = Widgets.Clickable("Button", parent, Skin, S(0.9f), NativeSkin.TextBright, () => click());
            button.text = text;
            button.alignment = TextAlignmentOptions.Center;
            Widgets.Fixed(button.rectTransform, S(1.5f), width > 0f ? S(width) : -1f);
            return button;
        }

        private TextMeshProUGUI TabButton(RectTransform parent, string text, Tab tab)
        {
            var button = Button(parent, text, 8f, () => Show(tab));
            _tabs.Add((tab, button));
            return button;
        }

        /// <summary>
        /// 값 칸은 모든 줄이 같은 폭이어야 화살표가 한 줄로 선다. 그 폭을 가장 긴 선택지에 맞춘다 -
        /// 고정 폭이었을 때 "게임 언어 따라가기" 가 한국어에서도 잘렸고, 번역은 더 길 수 있다.
        /// </summary>
        private void FitValueColumn()
        {
            var width = S(7f);
            foreach (var row in AllRows()) width = Mathf.Max(width, row.WidestChoice() + S(0.6f));
            width = Mathf.Min(width, S(WidthRatio * 0.4f));
            foreach (var row in AllRows()) row.SetValueWidth(width);
        }

        private IEnumerable<Row> AllRows()
        {
            foreach (var row in _rows) yield return row;
            foreach (var row in _extensionRows) yield return row;
        }

        private void Show(Tab tab)
        {
            _tab = tab;
            _general.SetActive(tab == Tab.Display);
            _shortcuts.SetActive(tab == Tab.Keys);
            _actionList.SetActive(tab == Tab.Actions);

            // 초점은 패드로 옮길 때만 생기므로, 마우스로 고른 탭은 밝기만으로는 구분되지 않는다.
            foreach (var (each, label) in _tabs)
            {
                label.color = each == tab ? NativeSkin.GoldEdge : NativeSkin.TextBright;
                label.fontStyle = each == tab ? FontStyles.Underline : FontStyles.Normal;
            }
            Refresh();
        }

        /// <summary>
        /// 창을 먼저 닫고 실행한다. 자동 배치도 미리보기도 격자를 보면서 하는 것이라 창이 덮고
        /// 있으면 결과를 볼 수 없고, 창이 열려 있는 동안에는 게임 시간도 멈춰 있다.
        /// </summary>
        private void Run(ActionRow action)
        {
            Close();
            action.Run();
        }

        private void BeginCapture(OptionRow option)
        {
            _selected = option;
            _result = "";
            _capture.Begin(Time.frameCount);
            if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
            Refresh();
        }

        private void Unbind(OptionRow option)
        {
            if (option.CannotUnbind)
            {
                _selected = option;
                _result = Tr("설정 창 단축키는 해제할 수 없습니다.");
                Refresh();
                return;
            }
            Change(option, () => option.Bind(Shortcut.Empty));
        }

        private void Change(OptionRow option, Action change)
        {
            _selected = option;
            try
            {
                change();
                _result = option.Label + ": " + PluginSettings.Describe(option.Shortcut());
            }
            catch (Exception ex)
            {
                _result = Tr("단축키 저장 실패: {0}", ex.Message);
                Log.Error("단축키 저장 실패: " + ex.Message);
            }
            Refresh();
        }

        private void CancelCapture()
        {
            _capture.Cancel();
            _result = Tr("지정을 취소했습니다.");
            Refresh();
        }

        protected override bool HandleEscape()
        {
            if (!_capture.BlocksShortcuts) return false;
            CancelCapture();
            return true;
        }

        protected override void Closed() => _capture.Cancel();

        protected override void Cleared()
        {
            _capture.Cancel();
            _rows.Clear();
            _extensionRows.Clear();
            _extensionArea = null;
            _keys.Clear();
            _tabs.Clear();
            _actionButtons.Clear();
            _selected = null;
        }

        public bool PollShortcutCapture()
        {
            if (!_capture.BlocksShortcuts) return false;
            if (!HasControl) _capture.Cancel();
            _supported ??= KeyInput.Keys
                .Where(key => key > KeyCode.None && key < KeyCode.Mouse0).Distinct().ToArray();
            _held.Clear();
            _pressed.Clear();
            foreach (var key in _supported)
            {
                if (KeyInput.Held(key)) _held.Add(key);
                if (KeyInput.Pressed(key)) _pressed.Add(key);
            }
            var capturing = _capture.Capturing;
            var wasBlocked = _capture.BlocksShortcuts;
            var blocked = _capture.Update(Time.frameCount, _held, _pressed, out var captured);
            if (captured.HasValue)
            {
                var shortcut = new Shortcut(captured.Value, _held.Where(IsModifier).ToArray());
                Change(_selected, () => _selected.Bind(shortcut));
            }
            else if (capturing && !_capture.Capturing)
                _result = Tr("지정을 취소했습니다.");
            if (IsOpen && (capturing != _capture.Capturing || wasBlocked != _capture.BlocksShortcuts)) Refresh();
            return blocked;
        }

        private static bool IsModifier(KeyCode key) =>
            key == KeyCode.LeftControl || key == KeyCode.RightControl ||
            key == KeyCode.LeftAlt || key == KeyCode.RightAlt ||
            key == KeyCode.LeftShift || key == KeyCode.RightShift ||
            key == KeyCode.LeftCommand || key == KeyCode.RightCommand ||
            key == KeyCode.LeftWindows || key == KeyCode.RightWindows || key == KeyCode.AltGr;

        public override void Refresh()
        {
            foreach (var row in AllRows()) row.Refresh();
            foreach (var row in _keys)
            {
                var warning = row.Option.Warning();
                row.Value.text = _capture.Capturing && row.Option == _selected
                    ? Tr("키 입력 대기…")
                    : (warning.Length > 0 ? "! " : "") + PluginSettings.Describe(row.Option.Shortcut());
            }
            foreach (var (action, label) in _actionButtons) label.text = ActionText(action);
            if (_controls != null) _controls.interactable = !_capture.BlocksShortcuts;
            if (_cancel != null) _cancel.transform.parent.gameObject.SetActive(_capture.Capturing);
            if (_note == null) return;
            SetHint(PadInput.InUse()
                ? Tr("B(취소)로 닫기")
                : Tr("ESC로 닫기 · 키 지정 중에는 ESC로 취소"));
            _note.text = Note();
            Widgets.FitHeight(_note, _noteSize, S(WidthRatio - 1.9f));
        }

        private static readonly string DimTag =
            "<color=#" + ColorUtility.ToHtmlStringRGB(NativeSkin.TextDim) + ">";

        /// <summary>버튼 옆에 같은 일을 하는 키를 적어, 키보드로 연 사람에게는 단축키 안내가 되게 한다.</summary>
        private static string ActionText(ActionRow action)
        {
            if (action.Key == null || action.Key.Value.MainKey == KeyCode.None) return action.Label;
            return action.Label + "  " + DimTag + PluginSettings.Describe(action.Key.Value) + "</color>";
        }

        private string Note()
        {
            if (_tab == Tab.Display) return Tr("화살표로 설정을 바꿉니다. 추천을 꺼도 배치 계산과 빌드 지정은 유지됩니다.");
            if (_tab == Tab.Actions)
                return Tr("누르면 이 창을 닫고 한 번 실행합니다. 패드는 가방·상자·상점 창에서 View(뒤로) 버튼으로 이 창을 엽니다.");
            if (_capture.Capturing)
                return Tr("누른 키를 먼저 놓고 원하는 키를 누르세요. Ctrl·Alt·Shift 조합 가능(좌우 구분). ESC는 취소입니다.");
            return (_result.Length > 0 ? _result + "\n" : "") +
                   (_selected != null && _selected.Warning().Length > 0 ? _selected.Warning() + "\n" : "") +
                   Tr("키 이름을 눌러 지정합니다. !는 충돌 가능성 또는 미지정 안내입니다. 다른 모드의 키는 확인하지 않습니다.");
        }

        /// <summary>한 줄. 이름표와 좌우 화살표, 그리고 지금 고른 값.</summary>
        private sealed class Row
        {
            private readonly OptionRow _row;
            private readonly TextMeshProUGUI _value;
            private readonly LayoutElement _valueSize;

            /// <summary>이 줄의 첫 화살표. 창을 열 때 컨트롤러 초점을 여기에 준다.</summary>
            public GameObject First { get; private set; }

            public GameObject Last { get; private set; }

            public Row(
                RectTransform parent, NativeSkin skin, float b, OptionRow row, Action<int> changed)
            {
                _row = row;

                var line = Widgets.Rect("Row_" + row.Label, parent);
                Widgets.Row(line, b * 0.3f);
                Widgets.Fixed(line, b * 1.5f);

                var label = Widgets.Label("Label", line, skin, b * 0.95f, NativeSkin.Text);
                label.text = row.Label;
                Widgets.Fixed(label.rectTransform, b * 1.5f).flexibleWidth = 1;

                First = Arrow(line, skin, b, "<", -1, changed);

                _value = Widgets.Label(
                    "Value", line, skin, b * 0.95f, NativeSkin.TextBright, TextAlignmentOptions.Center);
                _valueSize = Widgets.Fixed(_value.rectTransform, b * 1.5f, b * 7f);

                Last = Arrow(line, skin, b, ">", 1, changed);
            }

            private GameObject Arrow(
                RectTransform line, NativeSkin skin, float b, string glyph, int delta, Action<int> changed)
            {
                var arrow = Widgets.Clickable(
                    "Arrow", line, skin, b * 1.1f, NativeSkin.TextBright,
                    () =>
                    {
                        Step(delta);
                        changed(delta);
                    });
                arrow.text = glyph;
                arrow.alignment = TextAlignmentOptions.Center;
                Widgets.Fixed(arrow.rectTransform, b * 1.5f, b * 1.6f);
                return arrow.gameObject;
            }

            /// <summary>
            /// 양끝에서 멈춘다. 돌아가게 두었더니 불투명도 100%에서 왼쪽을 누르는 순간 55%로
            /// 떨어졌다 - 순서가 있는 값에서는 끝에서 반대쪽으로 튀는 것이 고장으로 읽힌다.
            /// </summary>
            private void Step(int delta)
            {
                var index = Mathf.Clamp(_row.Read() + delta, 0, _row.Choices.Length - 1);
                _row.Write(index);
            }

            public float WidestChoice()
            {
                var widest = 0f;
                foreach (var choice in _row.Choices)
                    widest = Mathf.Max(widest, _value.GetPreferredValues(choice, float.PositiveInfinity, 0f).x);
                return widest;
            }

            public void SetValueWidth(float width)
            {
                _valueSize.preferredWidth = width;
                _valueSize.minWidth = width;
            }

            public void Refresh()
            {
                var index = Mathf.Clamp(_row.Read(), 0, _row.Choices.Length - 1);
                _value.text = _row.Choices[index];
            }
        }
    }
}
