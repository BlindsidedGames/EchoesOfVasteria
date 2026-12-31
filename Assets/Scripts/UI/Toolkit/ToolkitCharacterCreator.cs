using Screen = UnityEngine.Device.Screen;
using System;
using System.Collections.Generic;
using System.Linq;
using Blindsided;
using TimelessEchoes.Characters;
using UnityEngine;
using UnityEngine.UIElements;
using static TimelessEchoes.UI.Toolkit.ToolkitGameplay;

namespace TimelessEchoes.UI.Toolkit
{
    public sealed partial class ToolkitCharacterCreator : MonoBehaviour
    {
        [SerializeField] private ToolkitTheme theme;
        [SerializeField] private ThemeStyleSheet runtimeTheme;
        [SerializeField] private PanelTextSettings textSettings;
        [SerializeField] private ToolkitForgeDefinition equipmentArt;
        [SerializeField] private ToolkitRunDefinition runArt;
        [SerializeField] private ToolkitNavigationDefinition navigationArt;
        [SerializeField] private Sprite taskIcon;
        private PanelSettings panel;
        private GameObject panelObject;
        private VisualElement root, sheet;
        private VisualElement colourPopup;
        private Button colourAnchor;
        private CharacterImage preview;
        private CharacterProfile owner, draft;
        private TextField nameInput;
        private Label status;
        private readonly Button[] presetLoad = new Button[3];
        private readonly List<Action> refreshChoices = new();
        private static readonly string[] HairColourOrder = {
            "Black", "Dark_Brown", "Brown", "Light_Brown", "Auburn", "Ginger",
            "Blonde", "Grey", "White", "Pink", "Purple", "Blue"
        };
        private static readonly string[] ClothingColourOrder = {
            "Black", "Grey", "White", "White_and_Brown", "Dark_Brown", "Brown", "Light_Brown",
            "Auburn", "Red", "Orange", "Ginger", "Blonde", "Green", "Blue", "Purple", "Pink"
        };
        private string pose = "Idle_Down";
        private int previewFacing;
        private float nextFrame;
        private bool optional;
        private bool draftHardcore, memorial, canChooseHardcore;
        private Action refreshLocale;
        private static string T(string key, string english, params object[] args) => ToolkitLocalization.Text(key, english, args);
        private void LocaleChanged() { if (memorial) { Hide(); ShowMemorial(); return; } CloseColourPicker(); refreshLocale?.Invoke(); foreach (var refresh in refreshChoices) refresh(); RefreshPresets(); }
        public bool IsOpen => root != null;
        public static bool BlocksWorldInput { get; private set; }

        private void Update()
        {
            if (!Oracle.oracle || !Oracle.oracle.HasLoadedCurrentSlotData) { if (IsOpen) Hide(); return; }
            if (IsOpen && owner != CharacterCreation.Current) Hide();
            if (IsOpen && GameManager.HardcoreFallen && !memorial) Hide();
            if (!IsOpen && GameManager.HardcoreFallen) ShowMemorial();
            if (!IsOpen && CharacterCreation.Required) Show(false);
            if (!IsOpen) return;
            var safe = Screen.safeArea;
            if (safe.width <= 0 || safe.height <= 0 || safe.xMax > Screen.width + 1 || safe.yMax > Screen.height + 1)
                safe = new Rect(0, 0, Screen.width, Screen.height);
            var scale = ToolkitResponsiveLayout.Scale(new Vector2Int(Screen.width, Screen.height));
            var area = new Rect(safe.x * scale, (Screen.height - safe.yMax) * scale, safe.width * scale, safe.height * scale);
            var preferredWidth = memorial ? 680 : 600;
            sheet.style.width = Mathf.Min(preferredWidth, area.width - 20);
            var preferredHeight = memorial ? (ToolkitResponsiveLayout.IsPortrait ? 610 : 400) : (ToolkitResponsiveLayout.IsPortrait ? 720 : 400);
            sheet.style.height = Mathf.Min(preferredHeight, area.height - 16);
            sheet.style.left = area.x + (area.width - Mathf.Min(preferredWidth, area.width - 20)) / 2;
            sheet.style.top = area.y + (area.height - Mathf.Min(preferredHeight, area.height - 16)) / 2;
            sheet.EnableInClassList("character-narrow", area.width < 540);
            if (memorial)
            {
                sheet.EnableInClassList("memorial-portrait", ToolkitResponsiveLayout.IsPortrait);
                root.style.display = TownWindowManager.Instance && TownWindowManager.Instance.HasOpenWindow ? DisplayStyle.None : DisplayStyle.Flex;
                preview.Set(CharacterEquipmentAppearance.Resolve(owner), CharacterCatalog.Load().Frame("Idle_Down", 0), false);
                return;
            }
            if (Time.unscaledTime < nextFrame) return;
            nextFrame = Time.unscaledTime + 1f / 12;
            preview.Set(draft, CharacterCatalog.Load().Frame(pose, Mathf.FloorToInt(Time.unscaledTime * 12)));
            var appearance = sheet.Q("character-image");
            if (appearance != null) appearance.style.scale = new Scale(new Vector3(previewFacing == 3 ? -1 : 1, 1, 1));
        }
        public bool Show(bool allowCancel = false)
        {
            if (TimelessEchoes.Platform.StartupDiagnostics.SkipMainUi) return false;
            if (GameManager.HardcoreFallen) return false;
            if (IsOpen) return true;
            var catalog = CharacterCatalog.Load();
            if (!theme || !runtimeTheme || !textSettings || !catalog || !Oracle.oracle || !Oracle.oracle.HasLoadedCurrentSlotData) return false;
            owner = CharacterCreation.Current; optional = allowCancel && !CharacterCreation.Required;
            canChooseHardcore = CharacterCreation.Required;
            draft = owner is { Modular: true } ? owner.Copy() : catalog.NewProfile();
            // Fresh profiles start with the catalog's authored default outfit.
            if (string.IsNullOrEmpty(draft.Chest)) draft = catalog.NewProfile();
            if (owner != null) draft.Name = owner.Name;
            NormalizeAppearance();
            CreatePanel("character-creator");
            ToolkitLocalization.Bind(L(sheet, "", "heading"), optional ? "character.edit-appearance" : "character.create", optional ? "Edit appearance" : "Create your character");
            var content = E(sheet, "character-content");
            var left = E(content, "character-preview-column");
            var portraitRow = E(left, "character-portrait-row");
            var actions = new[] { "Idle", "Run", "Fish", "Mine", "Water", "Combat" };
            var rows = new[] { "Idle", "Running", "Fishing_Cast", "Mine", "Watering", "SwordAttack_1" };
            var actionIndex = 0; previewFacing = 0; pose = "Idle_Down";
            void UpdatePose() { pose = rows[actionIndex] + "_" + (previewFacing == 0 ? "Down" : previewFacing == 2 ? "Up" : "Right"); nextFrame = 0; }
            var turnLeft = B(portraitRow, "‹", () => { previewFacing = (previewFacing + 3) % 4; UpdatePose(); }, "inventory-character-turn character-turn");
            turnLeft.name = "character-preview-left"; ToolkitLocalization.BindTooltip(turnLeft, "character.turn-left", "Turn left");
            var previewBox = E(portraitRow, "character-preview"); preview = new CharacterImage(previewBox, 1.5f);
            var turnRight = B(portraitRow, "›", () => { previewFacing = (previewFacing + 1) % 4; UpdatePose(); }, "inventory-character-turn character-turn");
            turnRight.name = "character-preview-right"; ToolkitLocalization.BindTooltip(turnRight, "character.turn-right", "Turn right");
            var previewControls = E(left, "character-preview-controls");
            Label actionLabel = null;
            void ChangeAction(int step) { actionIndex = (actionIndex + step + actions.Length) % actions.Length; actionLabel.text = T("character.action." + actions[actionIndex], actions[actionIndex]); UpdatePose(); }
            var previousAction = Arrow(previewControls, false, () => ChangeAction(-1));
            previousAction.name = "character-preview-previous-action"; ToolkitLocalization.BindTooltip(previousAction, "character.previous-animation", "Previous animation");
            actionLabel = L(previewControls, T("character.action.Idle", "Idle"), "character-animation-label"); actionLabel.name = "character-preview-pose";
            var nextAction = Arrow(previewControls, true, () => ChangeAction(1));
            nextAction.name = "character-preview-next-action"; ToolkitLocalization.BindTooltip(nextAction, "character.next-animation", "Next animation");
            var right = E(content, "character-options");
            nameInput = new TextField(T("character.name", "Name")) { name = "character-name", value = draft.Name, maxLength = 24 };
            right.Add(nameInput); nameInput.RegisterValueChangedCallback(e => { draft.Name = e.newValue; status.text = ""; });
            draftHardcore = Oracle.oracle.saveData.Hardcore;
            if (canChooseHardcore)
            {
                Button hardcore = null;
                hardcore = B(right, "", () => { draftHardcore = !draftHardcore; SetToggle(hardcore, draftHardcore, false); }, "settings-labelled-toggle");
                hardcore.name = "character-hardcore";
                ToolkitLocalization.Bind(L(hardcore, "", "strong"), "hardcore.mode", "Hardcore");
                SetToggle(hardcore, draftHardcore, false);
                var warning = L(right, "", "small muted"); warning.style.whiteSpace = WhiteSpace.Normal;
                ToolkitLocalization.Bind(warning, "hardcore.warning", "Death permanently ends this character. Carl’s reaps are safe.");
            }
            var scroll = ToolkitControls.RecessedScroll(right, "character-options-scroll", theme);
            refreshChoices.Clear();
            foreach (var slot in new[] { CharacterSlot.Head, CharacterSlot.Chest, CharacterSlot.Legs, CharacterSlot.Feet })
            {
                var choices = catalog.parts.Where(p => p.slot == slot && !p.IsArmour).ToList();
                if (slot == CharacterSlot.Head) choices.Insert(0, null);
                var row = E(scroll.contentContainer, "character-option-row"); row.name = "character-option-" + slot;
                var heading = E(row, "row character-option-heading");
                ToolkitLocalization.Bind(L(heading, "", "strong"), "character.slot." + slot, slot == CharacterSlot.Head ? "Hair" : slot == CharacterSlot.Chest ? "Top" : slot == CharacterSlot.Legs ? "Trousers" : "Shoes");
                var selectors = E(row, "row character-selectors");
                var styles = choices.Select(p => p?.Style ?? "").Distinct().ToList();
                var styleBox = E(selectors, "character-selector");
                var controls = E(styleBox, "row character-choice");
                Label label = null;
                Button colourButton = null;
                Label colourLabel = null;
                VisualElement selectedSwatch = null;
                List<CharacterCatalog.Part> Variants() => choices.Where(p => p != null && p.Style == catalog.Find(draft.Get(slot))?.Style).ToList();
                void Refresh() {
                    var selected = catalog.Find(draft.Get(slot));
                    label.text = selected == null ? T("common.none", "None") : T("character.style." + selected.Style, selected.StyleLabel);
                    ToolkitLocalization.BindTooltip(label, "character.style-count", "Style {0} of {1}", styles.IndexOf(selected?.Style ?? "") + 1, styles.Count);
                    colourLabel.text = selected == null ? "" : T("character.colour." + selected.Colour, selected.Colour.Replace('_', ' '));
                    PaintSwatch(selectedSwatch, selected?.Colour);
                    colourButton.style.display = string.IsNullOrEmpty(selected?.Colour) ? DisplayStyle.None : DisplayStyle.Flex;
                    colourButton.SetEnabled(Variants().Count > 1);
                    nextFrame = 0;
                }
                void ChangeStyle(int delta) {
                    CloseColourPicker();
                    var selected = catalog.Find(draft.Get(slot));
                    var index = styles.IndexOf(selected?.Style ?? "");
                    var style = styles[(Mathf.Max(0, index) + delta + styles.Count) % styles.Count];
                    var variants = choices.Where(p => p != null && p.Style == style).ToList();
                    var fallbackColour = catalog.Find(catalog.defaults.Get(slot))?.Colour;
                    var replacement = variants.FirstOrDefault(p => p.Colour == selected?.Colour)
                        ?? variants.FirstOrDefault(p => p.Colour == fallbackColour)
                        ?? variants.FirstOrDefault(p => p.Colour is "Brown" or "Black" or "Iron")
                        ?? variants.FirstOrDefault();
                    draft.Set(slot, replacement?.id ?? ""); Refresh();
                }
                var previous = Arrow(controls, false, () => ChangeStyle(-1)); previous.name = "character-previous-" + slot; ToolkitLocalization.BindTooltip(previous, "character.previous-style", "Previous style");
                label = L(controls, "", "character-choice-label"); label.name = "character-style-" + slot;
                var next = Arrow(controls, true, () => ChangeStyle(1)); next.name = "character-next-" + slot; ToolkitLocalization.BindTooltip(next, "character.next-style", "Next style");
                previous.SetEnabled(styles.Count > 1); next.SetEnabled(styles.Count > 1);
                if (styles.Count == 1) { previous.style.display = DisplayStyle.None; next.style.display = DisplayStyle.None; }
                colourButton = B(selectors, "", () => OpenColourPicker(colourButton, slot, Variants(), draft.Get(slot), part => {
                    draft.Set(slot, part.id); Refresh();
                }), "character-colour-button");
                colourButton.name = "character-colour-picker-" + slot;
                selectedSwatch = E(colourButton, "character-colour-swatch");
                colourLabel = L(colourButton, "", "character-choice-label"); colourLabel.name = "character-colour-" + slot;
                L(colourButton, "▾", "small");
                refreshChoices.Add(Refresh); Refresh();
            }
            var presets = E(sheet, "character-presets"); ToolkitLocalization.Bind(L(presets, "", "strong"), "character.saved", "Saved characters");
            var presetRow = E(presets, "row character-preset-row");
            for (var i = 0; i < 3; i++) {
                var index = i; var box = E(presetRow, "character-preset");
                presetLoad[i] = B(box, T("character.preset", "Preset {0}", i + 1), () => LoadPreset(index)); presetLoad[i].name = "character-load-preset-" + i;
                presetLoad[i].enableRichText = false;
                presetLoad[i].AddToClassList("character-load-preset");
                var save = B(box, "", () => SavePreset(index)); ToolkitLocalization.Bind(save, "common.save", "Save"); save.name = "character-save-preset-" + i;
                ToolkitLocalization.BindTooltip(save, "character.save-slot", "Save current character to slot {0}", i + 1);
            }
            status = L(sheet, "", "character-status"); status.name = "character-status";
            var footer = E(sheet, "row character-footer");
            Button cancel = null;
            if (optional)
            {
                cancel = B(footer, "", Hide);
                cancel.name = "character-cancel";
                ToolkitLocalization.Bind(cancel, "common.cancel", "Cancel");
            }
            var confirm = B(footer, "", Confirm); ToolkitLocalization.Bind(confirm, optional ? "character.save" : "character.start", optional ? "Save character" : "Start game"); confirm.name = "character-confirm";
            refreshLocale = () => { nameInput.label = T("character.name", "Name"); actionLabel.text = T("character.action." + actions[actionIndex], actions[actionIndex]); };
            ToolkitLocalization.Changed += LocaleChanged;
            RefreshPresets(); nextFrame = 0;
            if (optional) cancel.Focus();
            else nameInput.Focus();
            return true;
        }
        private void SavePreset(int index)
        {
            draft.Name = nameInput.value;
            status.text = CharacterPresetStore.TrySave(index, draft, out var error) ? T("character.preset-saved", "Saved to preset {0}.", index + 1) : error;
            RefreshPresets();
        }
        private void LoadPreset(int index)
        {
            if (!CharacterPresetStore.TryLoad(index, out var preset, out var error)) { status.text = error; return; }
            if (preset == null) return;
            // Preview a copy without changing the active save or replacing the current UI tree.
            draft = preset.Copy();
            CloseColourPicker(); NormalizeAppearance();
            nameInput.SetValueWithoutNotify(draft.Name);
            status.text = "";
            foreach (var refresh in refreshChoices) refresh();
            nextFrame = 0;
        }
        private void RefreshPresets()
        {
            for (var i = 0; i < 3; i++) {
                if (!CharacterPresetStore.TryLoad(i, out var preset, out var error)) { status.text = error; presetLoad[i].SetEnabled(false); continue; }
                presetLoad[i].text = string.IsNullOrWhiteSpace(preset?.Name) ? T("character.empty-preset", "Empty {0}", i + 1) : preset.Name;
                presetLoad[i].tooltip = preset == null ? T("character.no-preset", "No character saved") : T("character.load-preset", "Load {0}", preset.Name);
                presetLoad[i].SetEnabled(preset != null);
            }
        }
        private void Confirm()
        {
            var oracle = Oracle.oracle;
            if (!oracle || !oracle.HasLoadedCurrentSlotData || !oracle.CanBeginSaveMutation ||
                CharacterCreation.Current != owner) return;
            if (!CharacterProfile.TryName(nameInput.value, out var name, out var error)) { status.text = error; return; }
            NormalizeAppearance(); draft.Name = name; draft.Created = draft.Modular = true;
            var wasHardcore = oracle.saveData.Hardcore;
            if (canChooseHardcore && CharacterCreation.Required) oracle.saveData.Hardcore = draftHardcore;
            oracle.saveData.Character = draft.Copy();
            if (!oracle.SaveToSlot(oracle.CurrentSlot)) {
                oracle.saveData.Character = owner;
                oracle.saveData.Hardcore = wasHardcore;
                status.text = T("character.save-failed", "Your character could not be saved. Please try again."); return;
            }
            if (!owner.Created) GameplayAnalytics.First("character");
            Hide();
        }
        public void Hide()
        {
            var wasOpen = root != null;
            ToolkitLocalization.Changed -= LocaleChanged; refreshLocale = null;
            if (root != null) BlocksWorldInput = false;
            CloseColourPicker();
            preview?.Set(null, 0);
            root?.RemoveFromHierarchy(); root = null; preview = null; owner = null;
            refreshChoices.Clear();
            sheet = null; nameInput = null; status = null; draft = null;
            memorial = false;
            Array.Clear(presetLoad, 0, presetLoad.Length);
            if (panelObject) Destroy(panelObject); panelObject = null;
            if (panel) Destroy(panel); panel = null;
            if (wasOpen) CharacterCatalog.Load().ReleaseUnused(CharacterEquipmentAppearance.Resolve(CharacterCreation.Current));
        }
        private void OnDisable() => Hide();

        private static Button Arrow(VisualElement parent, bool right, Action action, string classes = "")
        {
            var button = B(parent, "", action, "character-arrow " + classes);
            var icon = ToolkitControls.Icon(Resources.Load<Sprite>("UI/Icons/" + (right ? "ArrowRight" : "ArrowLeft")));
            icon.AddToClassList("character-arrow-icon"); button.Add(icon);
            return button;
        }

        private void CloseColourPicker()
        {
            colourPopup?.RemoveFromHierarchy(); colourPopup = null;
            colourAnchor?.Focus(); colourAnchor = null;
        }

        private void OpenColourPicker(Button anchor, CharacterSlot slot, List<CharacterCatalog.Part> variants, string selected, Action<CharacterCatalog.Part> choose)
        {
            if (colourAnchor == anchor) { CloseColourPicker(); return; }
            CloseColourPicker(); colourAnchor = anchor;
            colourPopup = E(root, "character-colour-popup"); colourPopup.name = "character-colour-popup";
            colourPopup.RegisterCallback<PointerDownEvent>(e => { if (e.target == colourPopup) { CloseColourPicker(); e.StopPropagation(); } });
            colourPopup.RegisterCallback<KeyDownEvent>(e => { if (e.keyCode == KeyCode.Escape) { CloseColourPicker(); e.StopPropagation(); } });
            var menu = E(colourPopup, "surface character-colour-menu");
            var grid = E(menu, "character-colour-grid"); grid.name = "character-colours-" + slot;
            var order = slot == CharacterSlot.Head ? HairColourOrder : ClothingColourOrder;
            var colours = variants.Where(p => !string.IsNullOrEmpty(p.Colour))
                .OrderBy(p => { var index = Array.IndexOf(order, p.Colour); return index < 0 ? int.MaxValue : index; })
                .ThenBy(p => p.Colour, StringComparer.Ordinal).ToList();
            Button selectedButton = null;
            foreach (var part in colours) {
                var button = B(grid, "", () => { choose(part); CloseColourPicker(); }, "character-swatch-button");
                button.name = "character-colour-" + slot + "-" + part.Colour;
                button.tooltip = T("character.colour." + part.Colour, part.Colour.Replace('_', ' '));
                button.EnableInClassList("selected", part.id == selected);
                PaintSwatch(E(button, "character-colour-swatch"), part.Colour);
                if (part.id == selected) selectedButton = button;
            }
            void PositionMenu() {
                var bounds = root.worldBound;
                var point = root.WorldToLocal(anchor.worldBound.position);
                const float width = 130;
                var height = Mathf.Ceil(colours.Count / 4f) * 30 + 6;
                menu.style.width = width; menu.style.height = height;
                menu.style.left = Mathf.Clamp(point.x + anchor.worldBound.width - width, 6, Mathf.Max(6, bounds.width - width - 6));
                var below = point.y + anchor.worldBound.height;
                menu.style.top = below + height <= bounds.height - 6 ? below : Mathf.Max(6, point.y - height);
            }
            PositionMenu(); colourPopup.RegisterCallback<GeometryChangedEvent>(_ => PositionMenu());
            selectedButton?.Focus();
        }

        private void NormalizeAppearance()
        {
            draft.Accessory = "";
            var catalog = CharacterCatalog.Load();
            foreach (var slot in new[] { CharacterSlot.Head, CharacterSlot.Chest, CharacterSlot.Legs })
            {
                var part = catalog.Find(draft.Get(slot));
                if (part?.IsArmour != true) continue;
                var fallback = catalog.Find(catalog.defaults.Get(slot));
                var replacement = catalog.parts.FirstOrDefault(p => p.slot == slot && !p.IsArmour &&
                    p.Style == fallback?.Style && p.Colour == part.Colour) ?? fallback;
                draft.Set(slot, replacement?.id ?? "");
            }
        }

        private static void PaintSwatch(VisualElement swatch, string colour)
        {
            uint rgb = colour switch {
                "Black" => 0x363636, "Blonde" => 0xffeb57, "Brown" => 0x704643,
                "Dark_Brown" => 0x49302b, "Light_Brown" => 0xb58058, "Auburn" => 0xa14d36,
                "Ginger" => 0xffa214, "Grey" => 0x989898, "Blue" => 0x0098dc,
                "Green" => 0x1e6f50, "Orange" => 0xed7614, "Pink" => 0xf389f5,
                "Purple" => 0x93388f, "Red" => 0xea323c, "White" or "White_and_Brown" => 0xf9e6cf,
                _ => 0x514749
            };
            swatch.Clear(); swatch.style.backgroundColor = (Color)new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
            if (colour == "White_and_Brown") {
                var second = E(swatch, "character-colour-secondary"); second.style.backgroundColor = (Color)new Color32(112, 70, 67, 255);
            }
        }
    }
}
