using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MaterialDesignThemes.Wpf;
using TextBox = System.Windows.Controls.TextBox;

namespace RedeliAvad
{
    /// <summary>
    /// Modeless "Avade loomine" window: the creation form on the left, the Opening Manager panel on the right
    /// (the window grows when it opens). Results and validation messages appear in the action bar's result line;
    /// questions use in-window sheets instead of message boxes.
    /// </summary>
    public partial class MainWindow : Window, ISheetPresenter, IOpeningEditor
    {
        #region Fields
        private UIDocument _uiDoc;
        private Document _doc;
        private View _currentView;

        private readonly ThemeManager _themeManager;
        private ProjectSettings _settings;
        private bool _loadingUi;

        // Core placement + navigation via external events
        private PlaceIntersectionsHandler _handler;
        private ExternalEvent _placeEvent;
        private FocusNavigateHandler _navHandler;
        private ExternalEvent _navEvent;

        // Opening Manager panel. The handler + event are created in the constructor's valid API context —
        // ExternalEvent.Create may not be called later from a WPF button click.
        private OpeningManagerHandler _managerHandler;
        private ExternalEvent _managerEvent;
        private bool _isManagerOpen;
        private double _managerBaseWidth;
        private const double ManagerPanelWidth = 820;
        private const double ManagerMinWidth = 720;

        // Sheets
        private readonly Queue<SheetRequest> _sheetQueue = new Queue<SheetRequest>();
        private SheetRequest _sheet;
        private IInputElement _focusBeforeSheet;

        private const int MaxRoundCount = 12;
        #endregion

        #region Constructor
        public MainWindow(UIDocument uiDoc, Document doc, View currentView)
        {
            InitializeComponent();
            _themeManager = new ThemeManager(this);
            Loc.Instance.Lang = _themeManager.Language;
            _themeManager.ApplyTheme();

            _uiDoc = uiDoc;
            _doc = doc;
            _currentView = currentView;

            InitializeWindowPlacement();

            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;
            Closed += MainWindow_Closed;
            StateChanged += (s, e) => UpdateMaximizedState();
            PreviewKeyDown += OnPreviewKeyDown;
            Loc.LanguageChanged += OnLanguageChanged;

            _handler = new PlaceIntersectionsHandler { Report = ReportFromRevit, Placed = OnOpeningsPlaced };
            _placeEvent = ExternalEvent.Create(_handler);

            _navHandler = new FocusNavigateHandler { UiDoc = _uiDoc, Report = ReportFromRevit };
            _navEvent = ExternalEvent.Create(_navHandler);

            _managerHandler = new OpeningManagerHandler { UiDoc = _uiDoc };
            _managerEvent = ExternalEvent.Create(_managerHandler);
            ManagerPanel.Initialize(_uiDoc, _themeManager, _managerHandler, _managerEvent);
            ManagerPanel.CloseRequested += (s, e) => CollapseManager();
            ManagerPanel.AttentionCountChanged += UpdateManagerBadge;
        }
        #endregion

        #region Initialization
        private void InitializeWindowPlacement()
        {
            Width = Math.Max(MinWidth, _themeManager.WindowWidth);
            Height = Math.Max(MinHeight, _themeManager.WindowHeight);

            // Keep window on-screen
            Left = Math.Max(SystemParameters.VirtualScreenLeft,
                Math.Min(SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width, _themeManager.WindowLeft));
            Top = Math.Max(SystemParameters.VirtualScreenTop,
                Math.Min(SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Height, _themeManager.WindowTop));
        }

        /// <summary>
        /// Bump when the form's layout changes: the next time the window opens it sizes itself to show the whole
        /// form without scrolling. After that the user's own size is remembered and wins again.
        /// </summary>
        private const int CurrentLayoutVersion = 3;

        private void FitToContentIfLayoutChanged()
        {
            if (_themeManager.LayoutVersion >= CurrentLayoutVersion) return;
            _themeManager.LayoutVersion = CurrentLayoutVersion;
            FitHeightToContent();
            _themeManager.SaveConfig();
        }

        /// <summary>Grows or shrinks the window so the form needs no scrollbar (kept on the screen).</summary>
        private void FitHeightToContent()
        {
            if (FormScroll == null || WindowState != WindowState.Normal) return;
            UpdateLayout();
            var overflow = FormScroll.ExtentHeight - FormScroll.ViewportHeight;
            var work = SystemParameters.WorkArea;
            var target = Math.Max(MinHeight, Math.Min(work.Height, Height + overflow));
            Height = target;
            if (Top + Height > work.Bottom) Top = Math.Max(work.Top, work.Bottom - Height);
        }

        private void InitializeData()
        {
            _loadingUi = true;
            try
            {
                LoadLinks();
                LoadFamilySymbols();

                // Global (this computer): duplicates + tolerance, appearance, language.
                OnlyOncePerLocation.IsChecked = _themeManager.SkipDuplicatesOpt;
                TolMmBox.Text = _themeManager.TolMm.ToString("0.##");
                ThemeDark.IsChecked = _themeManager.IsDarkMode;
                ThemeLight.IsChecked = !_themeManager.IsDarkMode;
                LangEt.IsChecked = !Loc.Instance.IsEnglish;
                LangEn.IsChecked = Loc.Instance.IsEnglish;

                // Per project: link, shape, alignment, sizes.
                _settings = ProjectSettings.Load(CurrentDoc) ?? DefaultsFromGlobalConfig();
                ApplySettingsToUi(_settings);

                // Save when the user changes things
                LinkCombo.SelectionChanged += (_, __) => SaveSettings();
                OnlyOncePerLocation.Checked += (_, __) => SaveGlobalSettings();
                OnlyOncePerLocation.Unchecked += (_, __) => SaveGlobalSettings();
                TolMmBox.LostFocus += (_, __) => SaveGlobalSettings();
                AddBelowCheck.Checked += (_, __) => { UpdateAlignHelp(); SaveSettings(); };
                AddBelowCheck.Unchecked += (_, __) => { UpdateAlignHelp(); SaveSettings(); };
                RoundGapCheck.Checked += (_, __) => SaveSettings();
                foreach (var hc in HostChecks)
                {
                    hc.Checked += (_, __) => SaveSettings();
                    hc.Unchecked += (_, __) => SaveSettings();
                }
                RoundGapCheck.Unchecked += (_, __) => SaveSettings();
                foreach (var box in ProjectMmBoxes) box.LostFocus += (_, __) => SaveSettings();
            }
            catch (Exception ex)
            {
                ShowResult(L.T("Andmete laadimine ebaõnnestus: ") + ex.Message, true);
            }
            finally
            {
                _loadingUi = false;
            }
            UpdateShapeUi();
            UpdateAlignHelp();

            if (!_themeManager.GuideShown)
            {
                _themeManager.GuideShown = true;
                _themeManager.SaveConfig();
                ShowGuide();
            }
        }

        private Document CurrentDoc => _doc ?? _uiDoc?.Document;

        private IEnumerable<CheckBox> HostChecks => new[] { HostWallsCheck, HostBeamsCheck, HostFloorsCheck, HostOtherCheck };

        private HostKinds SelectedHosts =>
            (HostWallsCheck.IsChecked == true ? HostKinds.Walls : HostKinds.None) |
            (HostBeamsCheck.IsChecked == true ? HostKinds.Beams : HostKinds.None) |
            (HostFloorsCheck.IsChecked == true ? HostKinds.Floors : HostKinds.None) |
            (HostOtherCheck.IsChecked == true ? HostKinds.Other : HostKinds.None);

        private IEnumerable<TextBox> ProjectMmBoxes => new[] { WidthExtensionBox, DepthExtensionBox, HeightExtensionBox, BelowBox, DiameterBox, RoundGapBox };

        /// <summary>First use in a project: start from the last values used on this computer.</summary>
        private ProjectSettings DefaultsFromGlobalConfig()
        {
            var s = new ProjectSettings
            {
                ExtWidthMm = _themeManager.ExtWidthMm,
                ExtDepthMm = _themeManager.ExtDepthMm,
                ExtHeightMm = _themeManager.ExtHeightMm
            };
            // An older version may have remembered a custom family; keep using it unless it is a built-in one.
            if (!string.IsNullOrWhiteSpace(_themeManager.SelectedFamilyName) &&
                !BuiltInFamilies.IsBuiltInFamily(_themeManager.SelectedFamilyName) &&
                FindSymbol(_themeManager.SelectedFamilyName, _themeManager.SelectedTypeName) != null)
            {
                s.UseCustomFamily = true;
                s.CustomFamilyName = _themeManager.SelectedFamilyName;
                s.CustomTypeName = _themeManager.SelectedTypeName;
            }
            return s;
        }

        private void ApplySettingsToUi(ProjectSettings s)
        {
            var links = LinkCombo.ItemsSource as IList<RevitLinkInstance>;
            if (links != null && links.Count > 0)
            {
                var link = links.FirstOrDefault(l => l.UniqueId == s.LinkUniqueId)
                           ?? links.FirstOrDefault(l => string.Equals(l.Name, s.LinkName, StringComparison.OrdinalIgnoreCase))
                           ?? links[0];
                LinkCombo.SelectedItem = link;
            }

            HostWallsCheck.IsChecked = s.HostWalls;
            HostBeamsCheck.IsChecked = s.HostBeams;
            HostFloorsCheck.IsChecked = s.HostFloors;
            HostOtherCheck.IsChecked = s.HostOther;

            ShapeRectTile.IsChecked = s.Shape == OpeningShapeKind.Rectangular;
            ShapeRoundTile.IsChecked = s.Shape == OpeningShapeKind.Round;
            DiameterBox.Text = s.RoundDiameterMm.ToString("0.##");
            CountText.Text = Math.Max(1, Math.Min(MaxRoundCount, s.RoundCount)).ToString(CultureInfo.InvariantCulture);

            AlignBottom.IsChecked = s.Alignment == OpeningAlignment.Bottom;
            AlignCenter.IsChecked = s.Alignment == OpeningAlignment.Center;
            AddBelowCheck.IsChecked = s.AddBelow;
            RoundGapCheck.IsChecked = s.RoundGap;
            RoundGapBox.Text = s.RoundGapMm.ToString("0.##");
            BelowBox.Text = s.BelowMm.ToString("0.##");

            WidthExtensionBox.Text = s.ExtWidthMm.ToString("0.##");
            DepthExtensionBox.Text = s.ExtDepthMm.ToString("0.##");
            HeightExtensionBox.Text = s.ExtHeightMm.ToString("0.##");

            var custom = s.UseCustomFamily ? FindSymbol(s.CustomFamilyName, s.CustomTypeName) : null;
            UseCustomFamilyCheck.IsChecked = custom != null;
            if (custom != null) FamilyCombo.SelectedItem = custom;
        }

        /// <summary>Reads the form into the project settings (invalid numbers keep their previous value).</summary>
        private ProjectSettings ReadSettingsFromUi()
        {
            var s = _settings ?? new ProjectSettings();
            var link = LinkCombo.SelectedItem as RevitLinkInstance;
            s.LinkUniqueId = link?.UniqueId;
            s.LinkName = link?.Name;
            s.Shape = ShapeRoundTile.IsChecked == true ? OpeningShapeKind.Round : OpeningShapeKind.Rectangular;
            s.HostWalls = HostWallsCheck.IsChecked == true;
            s.HostBeams = HostBeamsCheck.IsChecked == true;
            s.HostFloors = HostFloorsCheck.IsChecked == true;
            s.HostOther = HostOtherCheck.IsChecked == true;
            s.Alignment = AlignCenter.IsChecked == true ? OpeningAlignment.Center : OpeningAlignment.Bottom;
            s.AddBelow = AddBelowCheck.IsChecked == true;
            s.RoundGap = RoundGapCheck.IsChecked == true;
            s.RoundCount = CurrentCount;

            double v;
            if (TryParseMm(BelowBox.Text, out v) && v >= 0) s.BelowMm = v;
            if (TryParseMm(RoundGapBox.Text, out v) && v >= 0) s.RoundGapMm = v;
            if (TryParseMm(WidthExtensionBox.Text, out v) && v >= 0) s.ExtWidthMm = v;
            if (TryParseMm(DepthExtensionBox.Text, out v) && v >= 0) s.ExtDepthMm = v;
            if (TryParseMm(HeightExtensionBox.Text, out v) && v >= 0) s.ExtHeightMm = v;
            if (TryParseMm(DiameterBox.Text, out v) && v > 0) s.RoundDiameterMm = v;

            var sym = FamilyCombo.SelectedItem as FamilySymbol;
            s.UseCustomFamily = UseCustomFamilyCheck.IsChecked == true && sym != null;
            s.CustomFamilyName = sym?.Family?.Name;
            s.CustomTypeName = sym?.Name;
            return s;
        }

        private void SaveSettings()
        {
            if (_loadingUi || _editItems != null) return; // edit mode never overwrites the project's settings
            _settings = ReadSettingsFromUi();
            _settings.SaveLocal(CurrentDoc);
            SaveGlobalSettings();
        }

        private void SaveGlobalSettings()
        {
            if (_loadingUi) return;
            _themeManager.SkipDuplicatesOpt = OnlyOncePerLocation.IsChecked == true;
            double v;
            if (TryParseMm(TolMmBox.Text, out v) && v >= 0) _themeManager.TolMm = v;
            if (_settings != null)
            {
                // Remembered as the starting point for projects that have no settings yet.
                _themeManager.ExtWidthMm = _settings.ExtWidthMm;
                _themeManager.ExtDepthMm = _settings.ExtDepthMm;
                _themeManager.ExtHeightMm = _settings.ExtHeightMm;
            }
            _themeManager.SaveConfig();
        }

        private void LoadLinks()
        {
            var doc = CurrentDoc;
            if (doc == null) return;

            var links = new FilteredElementCollector(doc)
                .OfClass(typeof(RevitLinkInstance))
                .Cast<RevitLinkInstance>()
                .Where(li => li.GetLinkDocument() != null)
                .OrderBy(li => li.Name)
                .ToList();

            LinkCombo.ItemsSource = links;
            if (links.Count > 0) LinkCombo.SelectedIndex = 0;
        }

        /// <summary>Family types for the "own family" option in Settings: loadable model families only.</summary>
        private void LoadFamilySymbols()
        {
            var doc = CurrentDoc;
            if (doc == null) return;

            var symbols = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Where(s => s.Category != null && !s.Category.IsTagCategory && s.Family != null &&
                            s.Category.CategoryType == CategoryType.Model)
                .OrderBy(s => s.Family.Name).ThenBy(s => s.Name)
                .ToList();

            FamilyCombo.ItemsSource = symbols;
        }

        private FamilySymbol FindSymbol(string familyName, string typeName)
        {
            var list = FamilyCombo.ItemsSource as IEnumerable<FamilySymbol>;
            if (list == null || string.IsNullOrWhiteSpace(familyName)) return null;
            return list.FirstOrDefault(s =>
                s.Family != null &&
                string.Equals(s.Family.Name, familyName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Name, typeName ?? "", StringComparison.OrdinalIgnoreCase));
        }
        #endregion

        #region Shape, count and alignment
        private int CurrentCount
        {
            get
            {
                int n;
                return int.TryParse(CountText.Text, out n) ? Math.Max(1, Math.Min(MaxRoundCount, n)) : 1;
            }
        }

        private void Shape_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            UpdateShapeUi();
            SaveSettings();
        }

        private void CountMinus_Click(object sender, RoutedEventArgs e) => SetCount(CurrentCount - 1);
        private void CountPlus_Click(object sender, RoutedEventArgs e) => SetCount(CurrentCount + 1);

        private void SetCount(int n)
        {
            CountText.Text = Math.Max(1, Math.Min(MaxRoundCount, n)).ToString(CultureInfo.InvariantCulture);
            SaveSettings();
        }

        private void Align_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            UpdateAlignHelp();
            SaveSettings();
        }

        #region Edit mode (change placed openings with the same form)
        private List<OpeningManagerItem> _editItems;
        private Action<OpeningResizePayload> _editApply;
        private ProjectSettings _settingsBeforeEdit;

        public void BeginEdit(List<OpeningManagerItem> items, Action<OpeningResizePayload> apply)
        {
            if (items == null || items.Count == 0) return;
            if (_editItems == null) _settingsBeforeEdit = ReadSettingsFromUi().Clone();
            _editItems = items;
            _editApply = apply;

            // Prefill from the first opening (a mixed selection gets the same new settings).
            var first = items[0];
            var spec = PlacementSpec.TryParse(first.Placement);
            var bottom = spec != null && spec.Alignment == OpeningAlignment.Bottom;
            var s = _settingsBeforeEdit.Clone();
            s.Shape = first.IsRound ? OpeningShapeKind.Round : OpeningShapeKind.Rectangular;
            s.Alignment = bottom ? OpeningAlignment.Bottom : OpeningAlignment.Center;
            s.AddBelow = bottom && spec.BottomMm > 0.05;
            if (s.AddBelow) s.BelowMm = spec.BottomMm;
            s.ExtWidthMm = first.ClearanceMm;
            s.ExtHeightMm = first.ClearanceHeightMm;
            s.ExtDepthMm = first.ClearanceDepthMm;
            if (first.IsRound)
            {
                if (first.DiameterMm > 0.1) s.RoundDiameterMm = first.DiameterMm;
                s.RoundCount = spec != null ? spec.Count : 1;
            }
            s.RoundGap = false;
            s.UseCustomFamily = false; // the form shows the shape tiles while editing

            _loadingUi = true;
            try { ApplySettingsToUi(s); }
            finally { _loadingUi = false; }

            EditTitleText.Text = items.Count == 1 ? L.T("Muudad üht ava") : L.F("Muudad {0} ava", items.Count);
            SetEditChrome(true);
            UpdateShapeUi();
            FormScroll.ScrollToTop();
            ShowResult("", false);
        }

        private void SetEditChrome(bool editing)
        {
            var on = editing ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            var off = editing ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            EditBanner.Visibility = on;
            EditActions.Visibility = on;
            CreateActions.Visibility = off;
            ModelSection.Visibility = off;
            CreatedSection.Visibility = off;
            SettingsButton.IsEnabled = !editing;
            // The table steps back while the form is being used to change its rows.
            ManagerPanel.IsHitTestVisible = !editing;
            ManagerPanel.Focusable = !editing;
            ManagerPanel.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(editing ? 0.35 : 1.0, TimeSpan.FromMilliseconds(180)));
        }

        private void EndEdit()
        {
            if (_editItems == null) return;
            _editItems = null;
            _editApply = null;
            _loadingUi = true;
            try { if (_settingsBeforeEdit != null) ApplySettingsToUi(_settingsBeforeEdit); }
            finally { _loadingUi = false; }
            _settingsBeforeEdit = null;
            SetEditChrome(false);
            UpdateShapeUi();
        }

        private void EditCancel_Click(object sender, RoutedEventArgs e) => EndEdit();

        private void EditApply_Click(object sender, RoutedEventArgs e)
        {
            if (_editItems == null) return;
            var round = ShapeRoundTile.IsChecked == true;
            var bottom = AlignBottom.IsChecked != false;

            double extW = 0, extH = 0, extD, below = 0, dia = 0, gap = 0;
            if (!ReadMm(DepthExtensionBox, L.T("Sügavus"), out extD)) return;
            if (!round && (!ReadMm(WidthExtensionBox, L.T("Laius"), out extW) || !ReadMm(HeightExtensionBox, L.T("Kõrgus"), out extH))) return;
            if (bottom && AddBelowCheck.IsChecked == true && !ReadMm(BelowBox, L.T("Varu all"), out below)) return;
            if (round)
            {
                if (!ReadMm(DiameterBox, L.T("Läbimõõt"), out dia)) return;
                if (dia <= 0) { ShowResult(L.T("Läbimõõt peab olema suurem kui 0."), true); DiameterBox.Focus(); return; }
                if (RoundGapCheck.IsChecked == true && !ReadMm(RoundGapBox, L.T("Vahe avade vahel"), out gap)) return;
            }

            var payload = new OpeningResizePayload
            {
                Shape = round ? OpeningShapeKind.Round : OpeningShapeKind.Rectangular,
                Alignment = bottom ? OpeningAlignment.Bottom : OpeningAlignment.Center,
                BelowMm = bottom && AddBelowCheck.IsChecked == true ? below : 0.0,
                ClearanceWidthMm = round ? (double?)null : extW,
                ClearanceHeightMm = round ? (double?)null : extH,
                ClearanceDepthMm = extD,
                DiameterMm = round ? dia : (double?)null,
                Count = round ? CurrentCount : (int?)null,
                GapMm = round ? gap : 0.0
            };
            var apply = _editApply;
            EndEdit();
            apply?.Invoke(payload);
        }
        #endregion

        /// <summary>Shows the options that matter for the chosen shape (or the custom family note).</summary>
        private void UpdateShapeUi()
        {
            var custom = UseCustomFamilyCheck.IsChecked == true && FamilyCombo.SelectedItem is FamilySymbol;
            var round = !custom && ShapeRoundTile.IsChecked == true;

            ShapeTiles.Visibility = custom ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            CustomFamilyNote.Visibility = custom ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            if (custom)
            {
                var sym = (FamilySymbol)FamilyCombo.SelectedItem;
                CustomFamilyText.Text = L.F("Oma perekond: {0} : {1}", sym.Family?.Name, sym.Name);
            }
            RoundOptions.Visibility = round ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

            // Round openings take their size from the diameter: only the depth clearance applies.
            var rect = !round;
            WidthField.Visibility = rect ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            HeightField.Visibility = WidthField.Visibility;
            WidthColumn.Width = rect ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            WidthGapColumn.Width = rect ? new GridLength(12) : new GridLength(0);
            HeightColumn.Width = rect ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            HeightGapColumn.Width = rect ? new GridLength(12) : new GridLength(0);
            UpdateAlignHelp();
        }

        private void UpdateAlignHelp()
        {
            var bottom = AlignBottom.IsChecked == true;
            var round = ShapeRoundTile.IsChecked == true && ShapeTiles.Visibility == System.Windows.Visibility.Visible;
            BelowOptions.Visibility = bottom ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

            if (!bottom)
                AlignHelp.Text = round
                    ? L.T("Ümarad avad on redeli keskjoonel.")
                    : L.T("Ava on redeli suhtes keskel; kõrguse varu lisatakse üles ja alla.");
            else if (AddBelowCheck.IsChecked == true)
                AlignHelp.Text = L.T("Ava põhi on redeli põhjast valitud varu võrra madalamal.");
            else
                AlignHelp.Text = round
                    ? L.T("Ümarate avade põhi on redeli põhjaga samal kõrgusel.")
                    : L.T("Ava põhi on redeli põhjaga samal kõrgusel; kõrguse varu läheb ainult üles.");
        }
        #endregion

        #region Window lifecycle + chrome
        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            InitializeData();
            // After the form has its final content (shape options etc.), so the measured height is right.
            Dispatcher.BeginInvoke(new Action(FitToContentIfLayoutChanged), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void MainWindow_Closing(object sender, CancelEventArgs e)
        {
            // Collapse the manager first so the saved window width is the base width.
            try { CollapseManager(); } catch { }
            SaveSettings();
        }

        private void MainWindow_Closed(object sender, EventArgs e)
        {
            Loc.LanguageChanged -= OnLanguageChanged;
            TempMemory.Clear();
        }

        private void UpdateMaximizedState()
        {
            // A maximized WindowChrome window extends past the work area by the resize frame; pad the content back in.
            var frame = SystemParameters.WindowResizeBorderThickness;
            RootGrid.Margin = WindowState == WindowState.Maximized
                ? new Thickness(frame.Left + 4, frame.Top + 4, frame.Right + 4, frame.Bottom + 4)
                : new Thickness(0);
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
        private void Close_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

        /// <summary>Texts built in code follow a language change (XAML texts update by binding).</summary>
        private void OnLanguageChanged(object sender, EventArgs e)
        {
            UpdateShapeUi();
            ManagerToggleText.Text = _isManagerOpen ? L.T("Sulge avade haldur") : L.T("Avade haldur");
            UpdateManagerBadge(_attentionCount);
            ShowResult(null, false);
        }
        #endregion

        #region Settings + guide
        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            SettingsHost.Visibility = System.Windows.Visibility.Visible;
            Motion.Play(SettingsCard, -10);
            Dispatcher.BeginInvoke(new Action(() => SettingsDone.Focus()), System.Windows.Threading.DispatcherPriority.Input);
        }

        private void SettingsDone_Click(object sender, RoutedEventArgs e) => CloseSettings();

        private void SettingsScrim_MouseDown(object sender, MouseButtonEventArgs e)
        {
            CloseSettings();
            e.Handled = true;
        }

        private void CloseSettings()
        {
            SaveGlobalSettings();
            SaveSettings();
            SettingsHost.Visibility = System.Windows.Visibility.Collapsed;
            SettingsButton.Focus();
        }

        private void Theme_Checked(object sender, RoutedEventArgs e)
        {
            if (_loadingUi || !IsLoaded) return;
            _themeManager.SetDarkMode(ThemeDark.IsChecked == true);
        }

        private void Lang_Checked(object sender, RoutedEventArgs e)
        {
            if (_loadingUi || !IsLoaded) return;
            var lang = LangEn.IsChecked == true ? Loc.English : Loc.Estonian;
            _themeManager.Language = lang;
            _themeManager.SaveConfig();
            Loc.Instance.Lang = lang;
        }

        private void UseCustomFamily_Changed(object sender, RoutedEventArgs e)
        {
            if (_loadingUi || !IsLoaded) return;
            if (UseCustomFamilyCheck.IsChecked == true && FamilyCombo.SelectedItem == null && FamilyCombo.Items.Count > 0)
                FamilyCombo.SelectedIndex = 0;
            UpdateShapeUi();
            SaveSettings();
        }

        private void FamilyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingUi || !IsLoaded) return;
            UpdateShapeUi();
            SaveSettings();
        }

        private void Help_Click(object sender, RoutedEventArgs e) => ShowGuide();

        /// <summary>Built-in instructions: the whole workflow in four short steps.</summary>
        private void ShowGuide()
        {
            ShowSheet(new SheetRequest
            {
                Title = L.T("Kuidas see töötab"),
                Message = L.T("1. Vali mudel ja elemendid (seinad, talad, vahelaed), millesse avad tulevad.\n\n" +
                              "2. Vali ava kuju: ristkülik või ümarad avad. Perekonnad on pluginas kaasas.\n\n" +
                              "3. Vali, kas ava joondub redeli põhjaga või on keskel, ja kui palju varu lisada.\n\n" +
                              "4. Vajuta „Loo kõik avad“ (või vali enne Revitis mõned redelid ja vajuta „Loo valitud“).\n\n" +
                              "Hiljem näitab „Avade haldur“, kas avad on veel õiges kohas, ja parandab need ühe klikiga. " +
                              "Seaded jäetakse iga projekti jaoks meelde."),
                PrimaryText = L.T("Selge")
            });
        }
        #endregion

        #region Result line
        /// <summary>Called by the Revit handlers (API thread) with the outcome of a run.</summary>
        private void ReportFromRevit(string text, bool isError) =>
            Dispatcher.BeginInvoke(new Action(() => ShowResult(text, isError)));

        private void ShowResult(string text, bool isError)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                ResultLine.Visibility = System.Windows.Visibility.Collapsed;
                return;
            }

            ResultText.Text = text;
            ResultIcon.Kind = isError ? PackIconKind.AlertCircleOutline : PackIconKind.CheckCircleOutline;
            ResultIcon.SetResourceReference(ForegroundProperty, isError ? "Status.Error" : "Status.Ok");
            ResultText.SetResourceReference(ForegroundProperty, isError ? "Status.Error" : "Text.Secondary");
            ResultLine.Visibility = System.Windows.Visibility.Visible;
            Motion.Play(ResultLine, 4);
        }
        #endregion

        #region Placement
        private void Run_Click(object sender, RoutedEventArgs e) => StartPlacement(null);

        private void Run_Selected_Click(object sender, RoutedEventArgs e)
        {
            var doc = CurrentDoc;
            var selIds = _uiDoc?.Selection?.GetElementIds();
            if (doc == null || selIds == null || selIds.Count == 0)
            {
                ShowResult(L.T("Vali Revitis üks või mitu kaablirenni ja proovi uuesti."), true);
                return;
            }

            // Trays + fittings only
            var filtered = selIds
                .Select(id => doc.GetElement(id))
                .Where(el => el != null &&
                             (el.IsCategory(BuiltInCategory.OST_CableTray) || el.IsCategory(BuiltInCategory.OST_CableTrayFitting)))
                .Select(el => el.Id)
                .ToList();

            if (filtered.Count == 0)
            {
                ShowResult(L.T("Valikus ei ole kaablirenne ega -ühendusi."), true);
                return;
            }

            StartPlacement(filtered);
        }

        /// <summary>Validates the form and raises the placement event (selectedTrays = null → whole model).</summary>
        private void StartPlacement(List<ElementId> selectedTrays)
        {
            var doc = CurrentDoc;
            if (doc == null)
            {
                ShowResult(L.T("Aktiivset dokumenti pole."), true);
                return;
            }

            var link = LinkCombo.SelectedItem as RevitLinkInstance;
            if (link == null)
            {
                ShowResult(LinkCombo.Items.Count == 0
                    ? L.T("Projektis pole laaditud linke. Lingi arhitektuuri või konstruktsiooni mudel ja ava aken uuesti.")
                    : L.T("Vali mudel, mille elementidesse avad tulevad."), true);
                LinkCombo.Focus();
                return;
            }
            if (SelectedHosts == HostKinds.None)
            {
                ShowResult(L.T("Vali vähemalt üks elemenditüüp, millesse avad teha."), true);
                HostWallsCheck.Focus();
                return;
            }

            var custom = UseCustomFamilyCheck.IsChecked == true ? FamilyCombo.SelectedItem as FamilySymbol : null;
            var round = custom == null && ShapeRoundTile.IsChecked == true;

            double tolMm, extWmm, extDmm, extHmm, belowMm = 0, diameterMm = 0;
            if (!ReadMm(TolMmBox, L.T("Tolerants"), out tolMm) ||
                !ReadMm(DepthExtensionBox, L.T("Sügavus"), out extDmm))
                return;
            if (round)
            {
                extWmm = 0;
                if (!ReadMm(DiameterBox, L.T("Läbimõõt"), out diameterMm)) return;
                if (diameterMm <= 0)
                {
                    ShowResult(L.T("Läbimõõt peab olema suurem kui 0."), true);
                    DiameterBox.Focus();
                    return;
                }
            }
            else if (!ReadMm(WidthExtensionBox, L.T("Laius"), out extWmm))
                return;
            if (!ReadMm(HeightExtensionBox, L.T("Kõrgus"), out extHmm)) return;
            if (AlignBottom.IsChecked == true && AddBelowCheck.IsChecked == true &&
                !ReadMm(BelowBox, L.T("Varu all"), out belowMm))
                return;

            _handler.UiDoc = _uiDoc ?? new UIDocument(doc);
            _handler.SelectedLink = link;
            _handler.Hosts = SelectedHosts;
            _handler.Symbol = custom;
            _handler.Shape = round ? OpeningShapeKind.Round : OpeningShapeKind.Rectangular;
            _handler.Alignment = AlignCenter.IsChecked == true ? OpeningAlignment.Center : OpeningAlignment.Bottom;
            _handler.BelowMm = AlignBottom.IsChecked == true && AddBelowCheck.IsChecked == true ? belowMm : 0.0;
            _handler.RoundDiameterMm = diameterMm;
            _handler.RoundCount = CurrentCount;
            double gapMm = 0.0;
            if (round && RoundGapCheck.IsChecked == true && !ReadMm(RoundGapBox, L.T("Vahe avade vahel"), out gapMm)) return;
            _handler.RoundGapMm = round && RoundGapCheck.IsChecked == true ? gapMm : 0.0;
            _handler.SkipDuplicates = OnlyOncePerLocation.IsChecked == true;
            _handler.ProximityTol = UnitUtils.ConvertToInternalUnits(tolMm, UnitTypeId.Millimeters);
            _handler.ExtWidth = UnitUtils.ConvertToInternalUnits(extWmm, UnitTypeId.Millimeters);
            _handler.ExtDepth = UnitUtils.ConvertToInternalUnits(extDmm, UnitTypeId.Millimeters);
            _handler.ExtHeight = UnitUtils.ConvertToInternalUnits(extHmm, UnitTypeId.Millimeters);
            _handler.UseSelectedOnly = selectedTrays != null;
            _handler.SelectedTrayIds = selectedTrays;

            SaveSettings();
            _handler.SettingsToStore = _settings;

            ShowResult(null, false);
            _placeEvent?.Raise();
        }

        /// <summary>Reads a non-negative millimetre value; on failure reports it and focuses the field.</summary>
        private bool ReadMm(TextBox box, string name, out double value)
        {
            if (TryParseMm(box.Text, out value) && value >= 0) return true;
            ShowResult(L.F("{0}: sisesta arv millimeetrites (nt 50).", name), true);
            if (!box.IsVisible && SettingsHost.Visibility != System.Windows.Visibility.Visible && box == TolMmBox)
                Settings_Click(null, null);
            box.Focus();
            box.SelectAll();
            return false;
        }

        /// <summary>Accepts both "12.5" and "12,5".</summary>
        private static bool TryParseMm(string text, out double value) =>
            double.TryParse((text ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        /// <summary>After a run that created openings: refresh the manager (if open) so the new rows show.</summary>
        private void OnOpeningsPlaced()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isManagerOpen) ManagerPanel.Activate();
            }));
        }
        #endregion

        #region Created openings navigation
        private void Prev_Click(object sender, RoutedEventArgs e) => Navigate(-1);
        private void Next_Click(object sender, RoutedEventArgs e) => Navigate(+1);

        private void Navigate(int delta)
        {
            _navHandler.UiDoc = _uiDoc ?? new UIDocument(_doc);
            _navHandler.Delta = delta;
            _navHandler.ExplicitId = null;
            _navEvent.Raise();
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            TempMemory.Clear();
            ShowResult(L.T("Loodud avade loend tühjendatud."), false);
        }
        #endregion

        #region Opening Manager panel
        private void OpenManager_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_isManagerOpen) CollapseManager();
                else ExpandManager();
            }
            catch (Exception ex)
            {
                ShowResult(L.T("Avade halduri avamine ebaõnnestus: ") + ex.Message, true);
            }
        }

        private void ExpandManager()
        {
            if (_isManagerOpen) return;

            _managerBaseWidth = ActualWidth;

            // Left column keeps its current width; the manager takes the rest.
            LeftColumn.Width = new GridLength(_managerBaseWidth);
            ManagerColumn.Width = new GridLength(1, GridUnitType.Star);
            ManagerPanel.Visibility = System.Windows.Visibility.Visible;

            MinWidth = _managerBaseWidth + ManagerMinWidth;
            Width = _managerBaseWidth + ManagerPanelWidth;

            // Keep the window on-screen when it grows to the right.
            var virtualRight = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth;
            if (Left + Width > virtualRight)
                Left = Math.Max(SystemParameters.VirtualScreenLeft, virtualRight - Width);

            ManagerChevron.Kind = PackIconKind.ChevronLeft;
            ManagerToggleText.Text = L.T("Sulge avade haldur");

            ManagerPanel.Activate();
            _isManagerOpen = true;
        }

        private void CollapseManager()
        {
            if (!_isManagerOpen) return;
            EndEdit(); // editing belongs to the manager's rows

            ManagerPanel.Deactivate();
            ManagerPanel.Visibility = System.Windows.Visibility.Collapsed;
            ManagerColumn.Width = new GridLength(0);
            LeftColumn.Width = new GridLength(1, GridUnitType.Star);

            MinWidth = 360;
            Width = _managerBaseWidth > 0 ? _managerBaseWidth : 400;

            ManagerChevron.Kind = PackIconKind.ChevronRight;
            ManagerToggleText.Text = L.T("Avade haldur");
            _isManagerOpen = false;
        }

        private int _attentionCount;

        /// <summary>Badge on the manager button: how many openings need attention after the last check.</summary>
        private void UpdateManagerBadge(int count)
        {
            _attentionCount = count;
            ManagerBadge.Visibility = count > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            ManagerBadgeText.Text = L.F("{0} vajab tähelepanu", count);
        }
        #endregion

        #region Sheets
        public void ShowSheet(SheetRequest request)
        {
            if (request == null) return;
            _sheetQueue.Enqueue(request);
            if (_sheet == null) NextSheet();
        }

        private void NextSheet()
        {
            var wasOpen = _sheet != null;
            _sheet = _sheetQueue.Count > 0 ? _sheetQueue.Dequeue() : null;

            if (_sheet == null)
            {
                SheetHost.Visibility = System.Windows.Visibility.Collapsed;
                var restore = _focusBeforeSheet as UIElement;
                _focusBeforeSheet = null;
                if (restore != null && restore.IsVisible && restore.IsEnabled) restore.Focus();
                return;
            }

            if (!wasOpen) _focusBeforeSheet = Keyboard.FocusedElement;

            SheetTitle.Text = _sheet.Title ?? "";
            SheetMessage.Text = _sheet.Message ?? "";
            SheetMessage.ClearValue(TextBlock.ForegroundProperty);
            SheetMessage.Visibility = string.IsNullOrEmpty(_sheet.Message) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            SheetPrimary.Content = _sheet.PrimaryText;
            SheetPrimary.Style = (Style)FindResource(_sheet.IsDestructive ? "Button.Destructive" : "Button.Primary");
            SheetSecondary.Content = _sheet.SecondaryText;
            SheetSecondary.Visibility = _sheet.HasSecondary ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            SheetInputPanel.Visibility = _sheet.HasInput ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            SheetInputLabel.Text = _sheet.InputLabel ?? "";
            SheetInput.Text = _sheet.InputText ?? "";
            BuildSheetFields(_sheet);

            SheetIcon.Kind = _sheet.IsError ? PackIconKind.AlertCircleOutline
                : _sheet.IsDestructive ? PackIconKind.AlertOutline
                : _sheet.HasSecondary ? PackIconKind.HelpCircleOutline
                : PackIconKind.InformationOutline;
            SheetIcon.SetResourceReference(ForegroundProperty,
                _sheet.IsError || _sheet.IsDestructive ? "Status.Error" : "Accent.Text");

            SheetHost.Visibility = System.Windows.Visibility.Visible;
            // The sheet drops from the title area and settles.
            Motion.Play(SheetCard, -10);
            var sheet = _sheet;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_sheet != sheet) return;
                var firstBox = sheet.HasFields ? FirstSheetFieldBox() : null;
                if (firstBox != null) { firstBox.Focus(); firstBox.SelectAll(); }
                else if (sheet.HasInput) SheetInput.Focus();
                else if (sheet.IsDestructive && sheet.HasSecondary) SheetSecondary.Focus(); // destructive is never the default
                else SheetPrimary.Focus();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        private void CompleteSheet(bool primary)
        {
            var r = _sheet;
            if (r == null) return;
            if (primary && r.HasFields && !ReadSheetFields(r)) return;
            var text = SheetInput.Text ?? "";
            NextSheet();
            r.Completed?.Invoke(primary, text);
        }

        private readonly List<TextBox> _sheetFieldBoxes = new List<TextBox>();
        private readonly List<FrameworkElement> _sheetFieldRows = new List<FrameworkElement>();
        private readonly List<int> _sheetChoice = new List<int>();

        private void BuildSheetFields(SheetRequest r)
        {
            SheetFieldsPanel.Children.Clear();
            _sheetFieldBoxes.Clear();
            _sheetFieldRows.Clear();
            _sheetChoice.Clear();
            SheetFieldsPanel.Visibility = r.HasFields ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            if (!r.HasFields) return;

            var group = "SheetChoice" + Guid.NewGuid().ToString("N");
            for (int fi = 0; fi < r.Fields.Count; fi++)
            {
                var f = r.Fields[fi];
                var idx = fi;
                _sheetChoice.Add((int)Math.Round(f.Value));
                if (f.IsChoice)
                {
                    var rowPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
                    rowPanel.Children.Add(new TextBlock { Text = f.Label ?? "", Style = (Style)FindResource("FormLabel"), Margin = new Thickness(0, 0, 0, 4) });
                    var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = f.Options.Length };
                    for (int oi = 0; oi < f.Options.Length; oi++)
                    {
                        var opt = oi;
                        var rb = new RadioButton
                        {
                            Content = f.Options[oi],
                            GroupName = group + fi,
                            Style = (Style)FindResource("Segment"),
                            IsChecked = (int)Math.Round(f.Value) == oi
                        };
                        rb.Checked += (_, __) => { _sheetChoice[idx] = opt; UpdateSheetFieldVisibility(r); };
                        grid.Children.Add(rb);
                    }
                    rowPanel.Children.Add(new Border { Style = (Style)FindResource("Segmented"), Child = grid });
                    SheetFieldsPanel.Children.Add(rowPanel);
                    _sheetFieldRows.Add(rowPanel);
                    _sheetFieldBoxes.Add(null);
                    continue;
                }

                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                var unit = new TextBlock { Text = f.Unit ?? "", Style = (Style)FindResource("Unit") };
                DockPanel.SetDock(unit, Dock.Right);
                var box = new TextBox
                {
                    Text = f.IsInteger ? ((int)Math.Round(f.Value)).ToString(CultureInfo.InvariantCulture) : f.Value.ToString("0.##", CultureInfo.InvariantCulture),
                    Style = (Style)FindResource("Input.Mm"),
                    ToolTip = f.ToolTip
                };
                System.Windows.Automation.AutomationProperties.SetName(box, f.Label ?? "");
                DockPanel.SetDock(box, Dock.Right);
                var label = new TextBlock { Text = f.Label ?? "", Style = (Style)FindResource("FormLabel") };
                row.Children.Add(unit);
                row.Children.Add(box);
                row.Children.Add(label);
                SheetFieldsPanel.Children.Add(row);
                _sheetFieldRows.Add(row);
                _sheetFieldBoxes.Add(box);
            }
            UpdateSheetFieldVisibility(r);
        }

        private bool IsSheetFieldShown(SheetRequest r, SheetField f)
        {
            if (f.ShowWhen == null) return true;
            var i = r.Fields.IndexOf(f.ShowWhen);
            return i >= 0 && IsSheetFieldShown(r, f.ShowWhen) && _sheetChoice[i] == f.ShowWhenIndex;
        }

        private void UpdateSheetFieldVisibility(SheetRequest r)
        {
            for (int i = 0; i < r.Fields.Count && i < _sheetFieldRows.Count; i++)
                _sheetFieldRows[i].Visibility = IsSheetFieldShown(r, r.Fields[i]) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        }

        private TextBox FirstSheetFieldBox() =>
            _sheetFieldBoxes.FirstOrDefault(b => b != null && b.IsVisible) ?? _sheetFieldBoxes.FirstOrDefault(b => b != null);

        /// <summary>Copies the field values back; false (and focus on the bad field) when a shown one isn't a valid number.</summary>
        private bool ReadSheetFields(SheetRequest r)
        {
            for (int i = 0; i < r.Fields.Count && i < _sheetFieldBoxes.Count; i++)
            {
                var f = r.Fields[i];
                f.WasShown = IsSheetFieldShown(r, f);
                if (f.IsChoice) { f.Value = _sheetChoice[i]; continue; }
                if (!f.WasShown) continue;
                var box = _sheetFieldBoxes[i];
                double v;
                if (!TryParseMm(box.Text, out v) || v < f.Min || v > f.Max || (f.IsInteger && Math.Abs(v - Math.Round(v)) > 1e-9))
                {
                    box.Focus();
                    box.SelectAll();
                    SheetMessage.Text = L.F("{0}: sisesta arv vahemikus {1}–{2}.", f.Label, f.Min.ToString("0.##"), f.Max.ToString("0.##"));
                    SheetMessage.Visibility = System.Windows.Visibility.Visible;
                    SheetMessage.SetResourceReference(TextBlock.ForegroundProperty, "Status.Error");
                    return false;
                }
                f.Value = v;
            }
            return true;
        }

        private void SheetPrimary_Click(object sender, RoutedEventArgs e) => CompleteSheet(true);
        private void SheetSecondary_Click(object sender, RoutedEventArgs e) => CompleteSheet(false);

        // Clicks on the dimmed content do nothing (the sheet needs an answer); they must not reach the page.
        private void Scrim_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_sheet == null && SettingsHost.Visibility == System.Windows.Visibility.Visible && e.Key == Key.Escape)
            {
                CloseSettings();
                e.Handled = true;
                return;
            }
            if (_sheet == null) return;

            if (e.Key == Key.Escape)
            {
                CompleteSheet(!_sheet.HasSecondary);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && !(Keyboard.FocusedElement is Button))
            {
                // In the multi-line field Enter adds a line; Ctrl+Enter confirms.
                if (Keyboard.FocusedElement == SheetInput && Keyboard.Modifiers != ModifierKeys.Control) return;
                CompleteSheet(true);
                e.Handled = true;
            }
        }
        #endregion
    }
}
