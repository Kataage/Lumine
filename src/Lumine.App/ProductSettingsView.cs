using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Lumine.Image;
using Lumine.Library;

namespace Lumine.App;

internal sealed record ProductSettingsSnapshot(
    BrowsePreferences ViewerDefaults,
    ThumbnailStorageMode PersistedThumbnailStorageMode,
    ThumbnailStorageMode EffectiveThumbnailStorageMode,
    long ThumbnailCacheByteLimit,
    long EncodedThumbnailMemoryByteLimit,
    AppDataPaths DataPaths,
    ThumbnailCacheStats CacheStats,
    IReadOnlyList<string> ScanExtensions,
    bool HasActiveLibrary,
    string? SettingsWarning,
    bool ThumbnailModeEnvironmentOverride)
{
    // Separate from compressed-thumbnail memory: this is the native
    // decoded Bitmap cache that normal-scroll lookahead actually fills.
    public long DecodedThumbnailByteLimit { get; init; } =
        Lumine.Core.CoreResourcePolicy.Default.DecodedThumbnailByteLimit;
    public string? MosaicExportFolder { get; init; }
    public string? WatermarkExportFolder { get; init; }
}

internal static class ProductSettingsView
{
    private static readonly IReadOnlyList<string> DensityLabels =
        Array.AsReadOnly(new[] { "コンパクト", "標準", "ゆったり" });

    private static readonly IReadOnlyList<string> ViewModeLabels =
        Array.AsReadOnly(new[] { "グリッド", "リスト" });

    private static readonly long[] DiskBudgetOptions =
    [
        1L * 1024 * 1024 * 1024,
        2L * 1024 * 1024 * 1024,
        4L * 1024 * 1024 * 1024,
        8L * 1024 * 1024 * 1024,
        16L * 1024 * 1024 * 1024,
        32L * 1024 * 1024 * 1024,
        64L * 1024 * 1024 * 1024,
        128L * 1024 * 1024 * 1024,
        256L * 1024 * 1024 * 1024
    ];

    private static readonly long[] MemoryBudgetOptions =
    [
        128L * 1024 * 1024,
        256L * 1024 * 1024,
        512L * 1024 * 1024,
        1024L * 1024 * 1024,
        2L * 1024 * 1024 * 1024,
        4L * 1024 * 1024 * 1024
    ];

    // Decoded presentation capacity is independent from compressed bytes.
    // The Core policy also enforces a separate bounded entry-count limit.
    private static readonly long[] DecodedBudgetOptions =
    [
        64L * 1024 * 1024,
        96L * 1024 * 1024,
        128L * 1024 * 1024,
        256L * 1024 * 1024,
        512L * 1024 * 1024,
        1024L * 1024 * 1024,
        2L * 1024 * 1024 * 1024
    ];

    public static Control Create(
        ProductSettingsSnapshot snapshot,
        Func<BrowsePreferences, Task> saveViewerDefaults,
        Func<ThumbnailStorageMode, Task> saveThumbnailMode,
        Func<long, Task> saveDiskBudget,
        Func<long, Task> saveMemoryBudget,
        Func<long, Task> saveDecodedBudget,
        Func<IReadOnlyList<string>, Task> saveScanExtensions,
        Func<Task> rescanCurrentLibrary,
        Func<Task<ThumbnailCacheStats>> clearCache,
        Func<Task> showDiagnostics,
        IReadOnlySet<string>? initiallyExpandedSections = null,
        Func<ImageDerivativeKind, Task<string?>>? chooseExportFolder = null,
        Func<ImageDerivativeKind, string?, Task>? saveExportFolder = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(saveViewerDefaults);
        ArgumentNullException.ThrowIfNull(saveThumbnailMode);
        ArgumentNullException.ThrowIfNull(saveDiskBudget);
        ArgumentNullException.ThrowIfNull(saveMemoryBudget);
        ArgumentNullException.ThrowIfNull(saveDecodedBudget);
        ArgumentNullException.ThrowIfNull(saveScanExtensions);
        ArgumentNullException.ThrowIfNull(rescanCurrentLibrary);
        ArgumentNullException.ThrowIfNull(clearCache);
        ArgumentNullException.ThrowIfNull(showDiagnostics);

        var root =
            new StackPanel
            {
                Spacing = LumineDesign.Space24,
                MaxWidth = 720,
                HorizontalAlignment =
                    HorizontalAlignment.Center
            };

        AutomationProperties.SetName(
            root,
            "設定コンテンツ");

        var heading =
            new StackPanel
            {
                Spacing = LumineDesign.Space4,
                Margin =
                    new Thickness(
                        LumineDesign.Space2,
                        0,
                        LumineDesign.Space2,
                        LumineDesign.Space4)
            };
        heading.Children.Add(
            new TextBlock
            {
                Text = "設定",
                Foreground = LumineDesign.Foreground,
                FontSize = LumineDesign.EmphasisFontSize,
                FontWeight = FontWeight.Bold
            });
        heading.Children.Add(
            new TextBlock
            {
                Text =
                    "表示やキャッシュなど、普段の使い方を調整します。",
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize =
                    LumineDesign.CaptionFontSize,
                TextWrapping =
                    TextWrapping.Wrap
            });
        root.Children.Add(heading);

        if (!string.IsNullOrWhiteSpace(
                snapshot.SettingsWarning))
        {
            root.Children.Add(
                CreateNotice(
                    "設定を一部既定値へ戻しました",
                    snapshot.SettingsWarning,
                    LumineDesign.Warning));
        }

        root.Children.Add(
            CreateViewerDefaults(
                snapshot,
                saveViewerDefaults));
        root.Children.Add(
            CreateScanExtensionSettings(
                snapshot,
                saveScanExtensions,
                rescanCurrentLibrary));
        root.Children.Add(
            CreateCacheSettings(
                snapshot,
                saveThumbnailMode,
                saveDiskBudget,
                saveMemoryBudget,
                saveDecodedBudget,
                clearCache,
                initiallyExpandedSections?.Contains("詳細設定") == true));
        root.Children.Add(
            CreateStorageSettings(
                snapshot,
                showDiagnostics,
                initiallyExpandedSections?.Contains(
                    "保存場所と診断の詳細") == true,
                chooseExportFolder, saveExportFolder));

        var scroll =
            new ScrollViewer
            {
                Content = root,
                HorizontalContentAlignment =
                    HorizontalAlignment.Stretch,
                HorizontalScrollBarVisibility =
                    Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility =
                    Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
            };
        AutomationProperties.SetName(
            scroll,
            "設定スクロール");

        return new Border
        {
            Background = LumineDesign.Background,
            Padding =
                new Thickness(
                    LumineDesign.PageGutter,
                    LumineDesign.Space16,
                    LumineDesign.PageGutter,
                    LumineDesign.PageGutter),
            Child = scroll
        };
    }

    private static StackPanel CreateViewerDefaults(
        ProductSettingsSnapshot snapshot,
        Func<BrowsePreferences, Task> save)
    {
        var content = CreateCardStack();

        var view =
            LumineDesign.ConfigureComboBox(
                new ComboBox
                {
                    MinWidth = 120,
                    ItemsSource =
                        ViewModeLabels,
                    SelectedIndex =
                        snapshot.ViewerDefaults.ViewMode
                            == BrowseViewMode.Grid
                                ? 0
                                : 1
                });
        var density =
            LumineDesign.ConfigureComboBox(
                new ComboBox
                {
                    MinWidth = 120,
                    ItemsSource =
                        DensityLabels,
                    SelectedIndex =
                        snapshot.ViewerDefaults.Density
                });
        var sort =
            LumineDesign.ConfigureComboBox(
                new ComboBox
                {
                    MinWidth = 210,
                    ItemsSource =
                        BrowseSortChoice.SettingsLabels,
                    SelectedIndex =
                        BrowseSortChoice.IndexOf(
                            snapshot.ViewerDefaults.SortOrder)
                });
        var status = CreateStatusText();

        var fields =
            new WrapPanel
            {
                Orientation =
                    Orientation.Horizontal
            };
        var viewField =
            CreateField(
                "表示",
                view);
        viewField.Margin =
            new Thickness(
                0,
                0,
                LumineDesign.Space12,
                LumineDesign.Space6);
        fields.Children.Add(viewField);

        var densityField =
            CreateField(
                "密度",
                density);
        densityField.Margin =
            new Thickness(
                0,
                0,
                LumineDesign.Space12,
                LumineDesign.Space6);
        fields.Children.Add(densityField);

        var sortField =
            CreateField(
                "並び順",
                sort);
        sortField.Margin =
            new Thickness(
                0,
                0,
                0,
                LumineDesign.Space6);
        fields.Children.Add(sortField);
        AutomationProperties.SetName(
            fields,
            "表示設定グループ");

        content.Children.Add(fields);
        content.Children.Add(status);

        // The controls remain mounted across saves. Keep the most
        // recently committed preferences, not the initial snapshot, as
        // the rollback target after a rejected settings-store write.
        var lastSavedDefaults = snapshot.ViewerDefaults;
        var updating = false;
        async Task SaveAsync()
        {
            if (updating)
            {
                return;
            }

            // Disabling the active selector during an async write can
            // drop keyboard focus. Return to that selector only if no
            // newer, live focus owner has taken precedence.
            var focusReturn =
                view.IsFocused
                    ? view
                    : density.IsFocused
                        ? density
                        : sort.IsFocused
                            ? sort
                            : null;
            updating = true;
            view.IsEnabled = false;
            density.IsEnabled = false;
            sort.IsEnabled = false;
            status.Foreground =
                LumineDesign.MutedForeground;
            status.Text = "保存しています…";

            try
            {
                var requested =
                    new BrowsePreferences(
                        view.SelectedIndex == 1
                            ? BrowseViewMode.List
                            : BrowseViewMode.Grid,
                        Math.Clamp(
                            density.SelectedIndex,
                            0,
                            2),
                        BrowseSortChoice.FromIndex(
                            sort.SelectedIndex));
                await save(requested);
                lastSavedDefaults = requested;
                status.Text =
                    "閲覧の既定値を保存しました。";
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceError(
                    exception.ToString());
                // Updating remains true while these programmatic
                // selections are restored, preventing reentrant saves
                // and preserving the actual write-error message.
                view.SelectedIndex =
                    lastSavedDefaults.ViewMode
                        == BrowseViewMode.List
                            ? 1
                            : 0;
                density.SelectedIndex = lastSavedDefaults.Density;
                sort.SelectedIndex =
                    BrowseSortChoice.IndexOf(lastSavedDefaults.SortOrder);
                status.Foreground = LumineDesign.Danger;
                status.Text =
                    "保存できませんでした。もう一度お試しください。";
            }
            finally
            {
                updating = false;
                view.IsEnabled = true;
                density.IsEnabled = true;
                sort.IsEnabled = true;
                if (focusReturn is not null
                    && TopLevel.GetTopLevel(focusReturn)
                        is Window owner)
                {
                    ProductDialogs.RestoreFocusIfEligible(
                        owner,
                        focusReturn);
                }
            }
        }

        view.SelectionChanged +=
            async (_, _) => await SaveAsync();
        density.SelectionChanged +=
            async (_, _) => await SaveAsync();
        sort.SelectionChanged +=
            async (_, _) => await SaveAsync();

        return CreateSettingsSection(
            "表示",
            "画像一覧の見え方と既定の並び順です。",
            content);
    }

    private static StackPanel CreateScanExtensionSettings(
        ProductSettingsSnapshot snapshot,
        Func<IReadOnlyList<string>, Task> save,
        Func<Task> rescan)
    {
        var content =
            CreateCardStack();

        var selected =
            snapshot.ScanExtensions
                .ToHashSet(
                    StringComparer.OrdinalIgnoreCase);
        var builtIn =
            LibraryFileTypes.DefaultExtensions
                .ToHashSet(
                    StringComparer.OrdinalIgnoreCase);
        var customExtensions =
            selected
                .Where(
                    extension =>
                        !builtIn.Contains(
                            extension))
                .ToHashSet(
                    StringComparer.OrdinalIgnoreCase);
        var controls =
            new List<(string Extension, CheckBox Control)>();
        var options =
            new WrapPanel
            {
                Orientation =
                    Orientation.Horizontal
            };

        foreach (var extension in
                 LibraryFileTypes.DefaultExtensions)
        {
            var check =
                LumineDesign.ConfigureCheckBox(
                    new CheckBox
                    {
                        Content =
                            extension,
                        IsChecked =
                            selected.Contains(
                                extension),
                        Margin =
                            new Thickness(
                                0,
                                0,
                                LumineDesign.Space12,
                                LumineDesign.Space6)
                    });
            AutomationProperties.SetName(
                check,
                $"読み込み対象 {extension}");
            controls.Add(
                (extension, check));
            options.Children.Add(
                check);
        }

        content.Children.Add(
            new TextBlock
            {
                Text = "標準形式",
                Foreground = LumineDesign.Foreground,
                FontSize = LumineDesign.CaptionFontSize,
                FontWeight = FontWeight.SemiBold
            });
        content.Children.Add(options);

        var status =
            CreateStatusText();

        content.Children.Add(
            new TextBlock
            {
                Text = "追加形式",
                Foreground = LumineDesign.Foreground,
                FontSize = LumineDesign.CaptionFontSize,
                FontWeight = FontWeight.SemiBold,
                Margin =
                    new Thickness(
                        0,
                        LumineDesign.Space4,
                        0,
                        0)
            });
        content.Children.Add(
            new TextBlock
            {
                Text =
                    "独自拡張子は検索対象を追加するための上級設定です。画像として実際に表示できるかはImage Coreの対応状況に依存します。",
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize =
                    LumineDesign.CaptionFontSize,
                TextWrapping =
                    TextWrapping.Wrap
            });

        var customOptions =
            new WrapPanel
            {
                Orientation =
                    Orientation.Horizontal
            };
        AutomationProperties.SetName(
            customOptions,
            "独自読み込み対象一覧");

        // The Add command is a stable keyboard fallback when a focused
        // extension removal button is detached. It is assigned after the
        // initial render, before any user-triggered removal can occur.
        Button? addCustomFocusTarget = null;

        void RefreshCustomOptions()
        {
            var previousRemovals =
                customOptions.Children
                    .OfType<Button>()
                    .ToArray();
            var focusedRemovalIndex =
                Array.FindIndex(
                    previousRemovals,
                    static button => button.IsFocused);
            if (focusedRemovalIndex >= 0)
            {
                addCustomFocusTarget?.Focus();
            }

            customOptions.Children.Clear();

            foreach (var extension in
                     customExtensions
                         .OrderBy(
                             static item => item,
                             StringComparer.Ordinal))
            {
                var remove =
                    LumineDesign.ConfigureSecondaryButton(
                        new Button
                        {
                            Content =
                                $"{extension} ×",
                            Margin =
                                new Thickness(
                                    0,
                                    0,
                                    LumineDesign.Space8,
                                    LumineDesign.Space6)
                        });
                AutomationProperties.SetName(
                    remove,
                    $"独自読み込み対象 {extension} を削除");
                remove.Click +=
                    (_, _) =>
                    {
                        customExtensions.Remove(
                            extension);
                        RefreshCustomOptions();
                        status.Foreground =
                            LumineDesign.MutedForeground;
                        status.Text =
                            $"{extension} を削除候補にしました。保存すると反映されます。";
                    };
                customOptions.Children.Add(
                    remove);
            }

            if (customExtensions.Count == 0)
            {
                customOptions.Children.Add(
                    new TextBlock
                    {
                        Text =
                            "独自拡張子はありません",
                        Foreground =
                            LumineDesign.MutedForeground,
                        FontSize =
                            LumineDesign.CaptionFontSize,
                        Margin =
                            new Thickness(
                                0,
                                LumineDesign.Space4,
                                0,
                                LumineDesign.Space6)
                    });
            }

            if (focusedRemovalIndex >= 0)
            {
                var nextRemovals =
                    customOptions.Children
                        .OfType<Button>()
                        .ToArray();
                if (nextRemovals.Length > 0
                    && nextRemovals[
                        Math.Min(
                            focusedRemovalIndex,
                            nextRemovals.Length - 1)]
                        .Focus())
                {
                    return;
                }

                addCustomFocusTarget?.Focus();
            }
        }

        RefreshCustomOptions();
        content.Children.Add(
            customOptions);

        var customInput =
            LumineDesign.ConfigureTextBox(
                new TextBox
                {
                    PlaceholderText =
                        "例: .jfif",
                    MinWidth = 180,
                    HorizontalAlignment =
                        HorizontalAlignment.Stretch
                });
        AutomationProperties.SetName(
            customInput,
            "独自読み込み対象を入力");

        var addCustom =
            LumineDesign.ConfigureSecondaryButton(
                new Button
                {
                    Content =
                        "追加",
                    MinWidth = 72
                });
        AutomationProperties.SetName(
            addCustom,
            "独自読み込み対象を追加");
        addCustomFocusTarget = addCustom;

        // Button and unmodified Enter in the input use the same
        // validation/staging path; nothing is persisted until Save.
        void StageCustomExtension()
        {
            if (!LibraryFileTypes.TryNormalizeExtension(
                    customInput.Text,
                    out var extension))
            {
                status.Foreground =
                    LumineDesign.Warning;
                status.Text =
                    "拡張子は . の後に英数字を指定してください（最大16文字）。";
                return;
            }

            if (builtIn.Contains(
                    extension))
            {
                var builtInControl =
                    controls.First(
                        item =>
                            string.Equals(
                                item.Extension,
                                extension,
                                StringComparison.OrdinalIgnoreCase));
                builtInControl.Control.IsChecked =
                    true;
                customInput.Text =
                    string.Empty;
                status.Foreground =
                    LumineDesign.MutedForeground;
                status.Text =
                    $"{extension} は既定形式です。有効にしました。";
                return;
            }

            if (!customExtensions.Add(
                    extension))
            {
                status.Foreground =
                    LumineDesign.MutedForeground;
                status.Text =
                    $"{extension} は既に追加されています。";
                return;
            }

            customInput.Text =
                string.Empty;
            RefreshCustomOptions();
            status.Foreground =
                LumineDesign.MutedForeground;
            status.Text =
                $"{extension} を追加候補にしました。保存すると反映されます。";
        }

        addCustom.Click +=
            (_, _) => StageCustomExtension();
        customInput.KeyDown +=
            (_, args) =>
            {
                if (args.Handled
                    || args.Key != Key.Enter
                    || args.KeyModifiers != KeyModifiers.None)
                {
                    return;
                }

                StageCustomExtension();
                args.Handled = true;
            };

        var customActions =
            new Grid
            {
                ColumnDefinitions =
                    new ColumnDefinitions("*,Auto"),
                ColumnSpacing =
                    LumineDesign.Space8,
                MaxWidth = 430,
                HorizontalAlignment =
                    HorizontalAlignment.Left
            };
        customActions.Children.Add(
            customInput);
        Grid.SetColumn(
            addCustom,
            1);
        customActions.Children.Add(
            addCustom);
        content.Children.Add(
            customActions);

        content.Children.Add(
            new TextBlock
            {
                Text =
                    "変更は今後のスキャン・同期に反映されます。既に登録済みの対象外ファイルを一覧から外す場合は、保存後に現在のライブラリを再スキャンしてください。",
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize =
                    LumineDesign.CaptionFontSize,
                TextWrapping =
                    TextWrapping.Wrap
            });

        var actions =
            new WrapPanel
            {
                Orientation =
                    Orientation.Horizontal
            };
        var saveButton =
            LumineDesign.ConfigurePrimaryButton(
                new Button
                {
                    Content =
                        "読み込み対象を保存",
                    Margin =
                        new Thickness(
                            0,
                            0,
                            LumineDesign.Space8,
                            LumineDesign.Space6)
                });
        AutomationProperties.SetName(
            saveButton,
            "読み込み対象を保存");

        var rescanButton =
            LumineDesign.ConfigureSecondaryButton(
                new Button
                {
                    Content =
                        "現在のライブラリを再スキャン",
                    IsEnabled =
                        snapshot.HasActiveLibrary,
                    Margin =
                        new Thickness(
                            0,
                            0,
                            0,
                            LumineDesign.Space6)
                });
        AutomationProperties.SetName(
            rescanButton,
            "現在のライブラリを再スキャン");

        saveButton.Click +=
            async (_, _) =>
            {
                var enabled =
                    controls
                        .Where(
                            static item =>
                                item.Control.IsChecked
                                == true)
                        .Select(
                            static item =>
                                item.Extension)
                        .Concat(
                            customExtensions)
                        .ToArray();
                if (enabled.Length == 0)
                {
                    status.Foreground =
                        LumineDesign.Warning;
                    status.Text =
                        "少なくとも1つの画像形式を有効にしてください。";
                    return;
                }

                // Disabling the focused command while a write is pending
                // removes its keyboard focus in Avalonia. Restore it only
                // when no newer input target has claimed focus, so a
                // user-initiated focus change during the await wins.
                var restoreSaveFocus = saveButton.IsFocused;
                saveButton.IsEnabled =
                    false;
                status.Foreground =
                    LumineDesign.MutedForeground;
                status.Text =
                    "保存しています…";
                try
                {
                    await save(
                        enabled);
                    status.Text =
                        "読み込み対象を保存しました。既存indexを更新する場合は再スキャンしてください。";
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        exception.ToString());
                    status.Foreground =
                        LumineDesign.Danger;
                    status.Text =
                        "読み込み対象を保存できませんでした。もう一度お試しください。";
                }
                finally
                {
                    saveButton.IsEnabled =
                        true;
                    if (restoreSaveFocus
                        && TopLevel.GetTopLevel(saveButton)
                            is Window owner)
                    {
                        ProductDialogs.RestoreFocusIfEligible(
                            owner,
                            saveButton);
                    }
                }
            };

        rescanButton.Click +=
            async (_, _) =>
            {
                // A focused command loses keyboard focus when disabled.
                // Restore it after the awaited rescan only if no newer
                // live focus target has taken precedence.
                var restoreRescanFocus = rescanButton.IsFocused;
                rescanButton.IsEnabled =
                    false;
                status.Foreground =
                    LumineDesign.MutedForeground;
                status.Text =
                    "ライブラリを再スキャンしています…";
                try
                {
                    await rescan();
                    status.Text =
                        "再スキャンが完了しました。";
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        exception.ToString());
                    status.Foreground =
                        LumineDesign.Danger;
                    status.Text =
                        "再スキャンを完了できませんでした。もう一度お試しください。";
                }
                finally
                {
                    rescanButton.IsEnabled =
                        snapshot.HasActiveLibrary;
                    if (restoreRescanFocus
                        && TopLevel.GetTopLevel(rescanButton)
                            is Window owner)
                    {
                        ProductDialogs.RestoreFocusIfEligible(
                            owner,
                            rescanButton);
                    }
                }
            };

        actions.Children.Add(
            saveButton);
        actions.Children.Add(
            rescanButton);

        var actionFooter =
            new StackPanel
            {
                Spacing = LumineDesign.Space6
            };
        AutomationProperties.SetName(
            actionFooter,
            "読み込み対象アクション");
        actionFooter.Children.Add(status);
        actionFooter.Children.Add(actions);

        content.Children.Add(
            CreateSettingsDivider());
        content.Children.Add(
            actionFooter);
        return CreateSettingsSection(
            "読み込み対象",
            "ライブラリへ取り込む画像形式を選びます。元画像ファイル自体は変更・削除しません。",
            content);
    }

    private static StackPanel CreateCacheSettings(
        ProductSettingsSnapshot snapshot,
        Func<ThumbnailStorageMode, Task> saveThumbnailMode,
        Func<long, Task> saveDiskBudget,
        Func<long, Task> saveMemoryBudget,
        Func<long, Task> saveDecodedBudget,
        Func<Task<ThumbnailCacheStats>> clearCache,
        bool expandAdvanced = false)
    {
        var content = CreateCardStack();

        var persistent =
            LumineDesign.ConfigureCheckBox(
                new CheckBox
                {
                    Content =
                        "表示用サムネイルを次回起動後も再利用する",
                    IsChecked =
                        snapshot.PersistedThumbnailStorageMode
                        == ThumbnailStorageMode.PersistentDisk
                });

        var cacheModeStatus =
            new TextBlock
            {
                Text =
                    snapshot.ThumbnailModeEnvironmentOverride
                        ? $"一時上書き中: 実際の動作は {DescribeMode(snapshot.EffectiveThumbnailStorageMode)}。"
                        : "変更は次回起動から有効です。",
                Foreground =
                    snapshot.ThumbnailModeEnvironmentOverride
                        ? LumineDesign.Warning
                        : LumineDesign.MutedForeground,
                FontSize = LumineDesign.CaptionFontSize,
                TextWrapping = TextWrapping.Wrap
            };

        var diskStats =
            new TextBlock
            {
                Text =
                    $"現在のキャッシュ: {snapshot.CacheStats.FileCount:N0}ファイル / {FormatBytes(snapshot.CacheStats.TotalBytes)}",
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize = LumineDesign.CaptionFontSize
            };

        var basicCache =
            new StackPanel
            {
                Spacing = LumineDesign.Space6
            };
        AutomationProperties.SetName(
            basicCache,
            "キャッシュ基本設定");
        basicCache.Children.Add(persistent);
        basicCache.Children.Add(cacheModeStatus);
        basicCache.Children.Add(diskStats);
        content.Children.Add(basicCache);

        var advanced =
            CreateCardStack();

        var diskBudgets =
            DiskBudgetOptions
                .Concat(
                    [snapshot.ThumbnailCacheByteLimit])
                .Distinct()
                .Order()
                .ToArray();
        var disk =
            LumineDesign.ConfigureComboBox(
                new ComboBox
                {
                    ItemsSource =
                        diskBudgets
                            .Select(
                                static value =>
                                    FormatBytes(value))
                            .ToArray(),
                    SelectedIndex =
                        Array.IndexOf(
                            diskBudgets,
                            snapshot.ThumbnailCacheByteLimit)
                });
        disk.MinWidth = 180;
        var diskField =
            CreateFieldWithDescription(
                "ディスク保持上限",
                disk,
                "再利用するサムネイルの最大保持量。変更は次回起動から有効です。");
        diskField.Width = 280;
        diskField.Margin =
            new Thickness(
                0,
                0,
                LumineDesign.Space12,
                LumineDesign.Space8);

        var budgets =
            MemoryBudgetOptions
                .Concat(
                    [snapshot.EncodedThumbnailMemoryByteLimit])
                .Distinct()
                .Order()
                .ToArray();
        var memory =
            LumineDesign.ConfigureComboBox(
                new ComboBox
                {
                    ItemsSource =
                        budgets
                            .Select(
                                static value =>
                                    FormatBytes(value))
                            .ToArray(),
                    SelectedIndex =
                        Array.IndexOf(
                            budgets,
                            snapshot.EncodedThumbnailMemoryByteLimit)
                });
        memory.MinWidth = 180;
        var memoryField =
            CreateFieldWithDescription(
                "高速再表示用メモリ上限",
                memory,
                "圧縮済みサムネイルの再利用に使うメモリです。画像先読み用の展開済みBitmapとは別で、変更は次回起動から有効です。");
        memoryField.Width = 280;
        memoryField.Margin =
            new Thickness(
                0,
                0,
                0,
                LumineDesign.Space8);

        // The owner's configured memory ceiling must actually govern
        // decoded image-ahead Bitmap residency. The separate selector
        // above only controls encoded thumbnails, not presentation.
        var decodedBudgets =
            DecodedBudgetOptions
                .Concat([snapshot.DecodedThumbnailByteLimit])
                .Distinct()
                .Order()
                .ToArray();
        var decoded = LumineDesign.ConfigureComboBox(
            new ComboBox
            {
                ItemsSource = decodedBudgets
                    .Select(static value => FormatBytes(value))
                    .ToArray(),
                SelectedIndex = Array.IndexOf(
                    decodedBudgets,
                    snapshot.DecodedThumbnailByteLimit),
                MinWidth = 180
            });
        var decodedField = CreateFieldWithDescription(
            "画像先読み用メモリ上限（展開済み）",
            decoded,
            "スクロール前に用意する画像Bitmapのメモリ枠です。表示中の画像を優先し、最大4096件の保護上限も適用します。変更は次回起動から有効です。");
        decodedField.Width = 280;
        decodedField.Margin = new Thickness(
            0,
            0,
            LumineDesign.Space12,
            LumineDesign.Space8);

        var budgetFields =
            new WrapPanel
            {
                Orientation =
                    Orientation.Horizontal
            };
        budgetFields.Children.Add(diskField);
        budgetFields.Children.Add(memoryField);
        budgetFields.Children.Add(decodedField);
        advanced.Children.Add(budgetFields);

        var clear =
            LumineDesign.ConfigureSecondaryButton(
                new Button
                {
                    Content = "表示用キャッシュを削除"
                });
        advanced.Children.Add(
            new TextBlock
            {
                Text = "メンテナンス",
                Foreground = LumineDesign.MutedForeground,
                FontSize = LumineDesign.CaptionFontSize,
                FontWeight = FontWeight.SemiBold
            });
        advanced.Children.Add(clear);

        content.Children.Add(
            new Expander
            {
                Header = "詳細設定",
                IsExpanded = expandAdvanced,
                HorizontalAlignment =
                    HorizontalAlignment.Stretch,
                Content = advanced
            });

        var status = CreateStatusText();
        content.Children.Add(status);

        // The initial immutable snapshot may be stale after another
        // successful change on this live page. Restore the last mode
        // that actually finished persisting on cancellation or error.
        var lastSavedMode =
            snapshot.PersistedThumbnailStorageMode;
        persistent.Click +=
            async (_, _) =>
            {
                var requested =
                    persistent.IsChecked == true
                        ? ThumbnailStorageMode.PersistentDisk
                        : ThumbnailStorageMode.MemoryOnly;
                var restorePersistentFocus =
                    persistent.IsFocused;
                persistent.IsEnabled = false;
                status.Foreground =
                    LumineDesign.MutedForeground;
                status.Text = "保存しています…";
                try
                {
                    await saveThumbnailMode(requested);
                    lastSavedMode = requested;
                    status.Text =
                        "キャッシュ方式を保存しました。次回起動から有効です。";
                }
                catch (OperationCanceledException)
                {
                    persistent.IsChecked =
                        lastSavedMode
                            == ThumbnailStorageMode.PersistentDisk;
                    status.Foreground =
                        LumineDesign.MutedForeground;
                    status.Text =
                        "変更をキャンセルしました。";
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        exception.ToString());
                    persistent.IsChecked =
                        lastSavedMode
                            == ThumbnailStorageMode.PersistentDisk;
                    status.Foreground = LumineDesign.Danger;
                    status.Text =
                        "保存できませんでした。もう一度お試しください。";
                }
                finally
                {
                    persistent.IsEnabled = true;
                    if (restorePersistentFocus
                        && TopLevel.GetTopLevel(persistent)
                            is Window owner)
                    {
                        ProductDialogs.RestoreFocusIfEligible(
                            owner,
                            persistent);
                    }
                }
            };

        // These three selectors remain mounted after each persistence
        // attempt. A failed write must not leave an unsaved budget on screen.
        // Restoring SelectedIndex raises SelectionChanged, so suppress that
        // single programmatic event rather than re-submitting a failed write.
        var lastSavedDiskBudget = snapshot.ThumbnailCacheByteLimit;
        var lastSavedMemoryBudget = snapshot.EncodedThumbnailMemoryByteLimit;
        var lastSavedDecodedBudget = snapshot.DecodedThumbnailByteLimit;
        var restoringBudgetSelection = false;
        void RestoreBudgetSelection(
            ComboBox selector,
            long[] options,
            long committedBytes)
        {
            restoringBudgetSelection = true;
            try
            {
                selector.SelectedIndex =
                    Array.IndexOf(options, committedBytes);
            }
            finally
            {
                restoringBudgetSelection = false;
            }
        }

        disk.SelectionChanged +=
            async (_, _) =>
            {
                if (restoringBudgetSelection
                    || disk.SelectedIndex < 0
                    || disk.SelectedIndex >= diskBudgets.Length)
                {
                    return;
                }

                var restoreKeyboardFocus = disk.IsFocused;
                disk.IsEnabled = false;
                status.Foreground =
                    LumineDesign.MutedForeground;
                status.Text = "保存しています…";
                try
                {
                    await saveDiskBudget(
                        diskBudgets[disk.SelectedIndex]);
                    lastSavedDiskBudget =
                        diskBudgets[disk.SelectedIndex];
                    status.Text =
                        "ディスク保持上限を保存しました。次回起動から有効です。";
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        exception.ToString());
                    RestoreBudgetSelection(
                        disk,
                        diskBudgets,
                        lastSavedDiskBudget);
                    status.Foreground = LumineDesign.Danger;
                    status.Text =
                        "保存できませんでした。もう一度お試しください。";
                }
                finally
                {
                    disk.IsEnabled = true;
                    if (restoreKeyboardFocus
                        && TopLevel.GetTopLevel(disk)
                            is Window owner)
                    {
                        ProductDialogs.RestoreFocusIfEligible(
                            owner,
                            disk);
                    }
                }
            };

        memory.SelectionChanged +=
            async (_, _) =>
            {
                if (restoringBudgetSelection
                    || memory.SelectedIndex < 0
                    || memory.SelectedIndex >= budgets.Length)
                {
                    return;
                }

                var restoreKeyboardFocus = memory.IsFocused;
                memory.IsEnabled = false;
                status.Foreground =
                    LumineDesign.MutedForeground;
                status.Text = "保存しています…";
                try
                {
                    await saveMemoryBudget(
                        budgets[memory.SelectedIndex]);
                    lastSavedMemoryBudget =
                        budgets[memory.SelectedIndex];
                    status.Text =
                        "メモリ上限を保存しました。次回起動から有効です。";
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        exception.ToString());
                    RestoreBudgetSelection(
                        memory,
                        budgets,
                        lastSavedMemoryBudget);
                    status.Foreground = LumineDesign.Danger;
                    status.Text =
                        "保存できませんでした。もう一度お試しください。";
                }
                finally
                {
                    memory.IsEnabled = true;
                    if (restoreKeyboardFocus
                        && TopLevel.GetTopLevel(memory)
                            is Window owner)
                    {
                        ProductDialogs.RestoreFocusIfEligible(
                            owner,
                            memory);
                    }
                }
            };

        decoded.SelectionChanged +=
            async (_, _) =>
            {
                if (restoringBudgetSelection
                    || decoded.SelectedIndex < 0
                    || decoded.SelectedIndex >= decodedBudgets.Length)
                {
                    return;
                }

                var restoreKeyboardFocus = decoded.IsFocused;
                decoded.IsEnabled = false;
                status.Foreground = LumineDesign.MutedForeground;
                status.Text = "保存しています…";
                try
                {
                    await saveDecodedBudget(
                        decodedBudgets[decoded.SelectedIndex]);
                    lastSavedDecodedBudget =
                        decodedBudgets[decoded.SelectedIndex];
                    status.Text =
                        "画像先読み用メモリ上限を保存しました。次回起動から有効です。";
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        exception.ToString());
                    RestoreBudgetSelection(
                        decoded,
                        decodedBudgets,
                        lastSavedDecodedBudget);
                    status.Foreground = LumineDesign.Danger;
                    status.Text =
                        "先読み用メモリ上限を保存できませんでした。もう一度お試しください。";
                }
                finally
                {
                    decoded.IsEnabled = true;
                    if (restoreKeyboardFocus
                        && TopLevel.GetTopLevel(decoded)
                            is Window owner)
                    {
                        ProductDialogs.RestoreFocusIfEligible(
                            owner,
                            decoded);
                    }
                }
            };

        clear.Click +=
            async (_, _) =>
            {
                var restoreClearFocus = clear.IsFocused;
                clear.IsEnabled = false;
                status.Foreground =
                    LumineDesign.MutedForeground;
                status.Text = "キャッシュを削除しています…";
                try
                {
                    var refreshedStats =
                        await clearCache();
                    // A cache deletion does not replace this Settings tree:
                    // show fresh measured usage in the same mounted page.
                    diskStats.Text =
                        $"現在のキャッシュ: {refreshedStats.FileCount:N0}ファイル / {FormatBytes(refreshedStats.TotalBytes)}";
                    status.Text =
                        "表示用キャッシュを削除しました。元画像・タグ・評価・公開履歴などのユーザーデータは変更していません。";
                }
                catch (OperationCanceledException)
                {
                    status.Foreground =
                        LumineDesign.MutedForeground;
                    status.Text =
                        "削除をキャンセルしました。";
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        exception.ToString());
                    status.Foreground = LumineDesign.Danger;
                    status.Text =
                        "キャッシュを削除できませんでした。もう一度お試しください。";
                }
                finally
                {
                    clear.IsEnabled = true;
                    if (restoreClearFocus
                        && TopLevel.GetTopLevel(clear)
                            is Window owner)
                    {
                        ProductDialogs.RestoreFocusIfEligible(
                            owner,
                            clear);
                    }
                }
            };

        return CreateSettingsSection(
            "パフォーマンスとキャッシュ",
            "表示速度と、再起動後にサムネイルを再利用するかを設定します。",
            content);
    }

    private static StackPanel CreateDerivativeExportSettings(
        ProductSettingsSnapshot snapshot,
        Func<ImageDerivativeKind, Task<string?>> choose,
        Func<ImageDerivativeKind, string?, Task> save)
    {
        var content = CreateCardStack();
        content.Children.Add(CreateSectionHeader("画像の書き出し",
            "モザイクと透かしの保存先を個別に設定します。元画像や既存ファイルは上書きしません。"));
        var status = new TextBlock
        {
            Foreground = LumineDesign.MutedForeground,
            TextWrapping = TextWrapping.Wrap
        };
        var actions = new List<Button>();
        foreach (var kind in new[] { ImageDerivativeKind.Mosaic, ImageDerivativeKind.Watermark })
        {
            var label = kind == ImageDerivativeKind.Mosaic ? "モザイク" : "透かし";
            var current = kind == ImageDerivativeKind.Mosaic
                ? snapshot.MosaicExportFolder : snapshot.WatermarkExportFolder;
            var value = new TextBlock
            {
                Text = current ?? "未設定",
                Foreground = LumineDesign.MutedForeground,
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetName(value, label + "出力先フォルダー");
            var chooseButton = LumineDesign.ConfigureSecondaryButton(new Button { Content = "フォルダーを選択…" });
            var clearButton = LumineDesign.ConfigureTertiaryButton(new Button { Content = "設定を解除" });
            AutomationProperties.SetName(chooseButton, label + "出力先を選択");
            AutomationProperties.SetName(clearButton, label + "出力先設定を解除");
            actions.Add(chooseButton);
            actions.Add(clearButton);

            async Task ChangeAsync(bool clear)
            {
                foreach (var action in actions) action.IsEnabled = false;
                try
                {
                    var path = clear ? null : await choose(kind);
                    if (!clear && path is null) return;
                    await save(kind, path);
                    value.Text = path ?? "未設定";
                    status.Foreground = LumineDesign.MutedForeground;
                    status.Text = label + "の出力先を保存しました。";
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or ArgumentException or InvalidOperationException)
                {
                    status.Foreground = LumineDesign.Warning;
                    status.Text = "出力先を保存できませんでした。フォルダーとアクセス権を確認してください。";
                }
                finally
                {
                    foreach (var action in actions) action.IsEnabled = true;
                }
            }
            chooseButton.Click += async (_, _) => await ChangeAsync(clear: false);
            clearButton.Click += async (_, _) => await ChangeAsync(clear: true);
            var buttons = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = LumineDesign.Space8, LineSpacing = LumineDesign.Space4 };
            buttons.Children.Add(chooseButton);
            buttons.Children.Add(clearButton);
            var row = CreateCardStack();
            row.Children.Add(value);
            row.Children.Add(buttons);
            content.Children.Add(CreateField(label + "の保存先", row));
            content.Children.Add(CreateSettingsDivider());
        }
        content.Children.Add(status);
        return content;
    }

    private static StackPanel CreateStorageSettings(
        ProductSettingsSnapshot snapshot,
        Func<Task> showDiagnostics,
        bool expandDetails = false,
        Func<ImageDerivativeKind, Task<string?>>? chooseExportFolder = null,
        Func<ImageDerivativeKind, string?, Task>? saveExportFolder = null)
    {
        var content = CreateCardStack();

        content.Children.Add(
            CreateKeyValue(
                "Lumineのデータ",
                snapshot.DataPaths.IsPortable
                    ? "アプリと一緒に持ち運べる場所へ保存"
                    : "このPCのユーザー領域へ保存"));

        content.Children.Add(
            new TextBlock
            {
                Text =
                    snapshot.DataPaths.IsPortable
                        ? "Lumine本体のフォルダーごと移動できます。"
                        : "通常利用では保存先の詳細を意識する必要はありません。",
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize = LumineDesign.CaptionFontSize,
                TextWrapping = TextWrapping.Wrap
            });

        // Output destinations belong to the existing data section rather
        // than adding a fifth top-level settings surface.
        if (chooseExportFolder is not null && saveExportFolder is not null)
        {
            content.Children.Add(CreateSettingsDivider());
            content.Children.Add(CreateDerivativeExportSettings(snapshot, chooseExportFolder, saveExportFolder));
        }

        var details =
            CreateCardStack();
        details.Children.Add(
            CreateKeyValue(
                "データ",
                snapshot.DataPaths.RootPath));
        details.Children.Add(
            CreateKeyValue(
                "メタデータ",
                snapshot.DataPaths.DatabasePath));
        details.Children.Add(
            CreateKeyValue(
                "設定",
                snapshot.DataPaths.SettingsPath));
        details.Children.Add(
            CreateKeyValue(
                "一時キャッシュ",
                snapshot.DataPaths.ThumbnailCachePath));
        details.Children.Add(
            CreateKeyValue(
                "ログ",
                snapshot.DataPaths.LogsPath));

        if (!snapshot.DataPaths.IsPortable)
        {
            details.Children.Add(
                new TextBlock
                {
                    Text =
                        "ポータブル利用が必要な場合は、起動オプションまたは portable.flag で切り替えられます。",
                    Foreground =
                        LumineDesign.MutedForeground,
                    FontSize = LumineDesign.CaptionFontSize,
                    TextWrapping = TextWrapping.Wrap
                });
        }

        var diagnostics =
            LumineDesign.ConfigureSecondaryButton(
                new Button
                {
                    Content = "診断情報を開く",
                    HorizontalAlignment =
                        HorizontalAlignment.Left
                });
        var diagnosticsStatus = CreateStatusText();
        diagnostics.Click +=
            async (_, _) =>
            {
                // The command is disabled while diagnostics is open.
                // Capture its original owner before awaiting the modal,
                // then restore focus only after the command is enabled.
                var owner =
                    TopLevel.GetTopLevel(diagnostics)
                        as Window;
                diagnostics.IsEnabled = false;
                diagnosticsStatus.Text = string.Empty;
                try
                {
                    await showDiagnostics();
                }
                catch (OperationCanceledException)
                {
                    diagnosticsStatus.Foreground =
                        LumineDesign.MutedForeground;
                    diagnosticsStatus.Text =
                        "診断情報の表示を中止しました。";
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError(
                        exception.ToString());
                    diagnosticsStatus.Foreground =
                        LumineDesign.Danger;
                    diagnosticsStatus.Text =
                        "診断情報を開けませんでした。もう一度お試しください。";
                }
                finally
                {
                    diagnostics.IsEnabled = true;
                    if (owner is not null)
                    {
                        ProductDialogs.RestoreFocusIfEligible(
                            owner,
                            diagnostics);
                    }
                }
            };
        details.Children.Add(
            new TextBlock
            {
                Text = "不具合調査",
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize =
                    LumineDesign.CaptionFontSize,
                FontWeight =
                    FontWeight.SemiBold,
                Margin =
                    new Thickness(
                        0,
                        LumineDesign.Space8,
                        0,
                        0)
            });
        details.Children.Add(diagnostics);
        details.Children.Add(diagnosticsStatus);

        content.Children.Add(
            new Expander
            {
                Header = "保存場所と診断の詳細",
                IsExpanded = expandDetails,
                HorizontalAlignment =
                    HorizontalAlignment.Stretch,
                Content = details
            });

        return CreateSettingsSection(
            "ライブラリとデータ",
            "元画像はそのまま参照し、管理データと新規書き出し先を設定します。",
            content);
    }

    private static StackPanel CreateCardStack() =>
        new()
        {
            Spacing = LumineDesign.Space8
        };

    private static StackPanel CreateSettingsSection(
        string title,
        string description,
        Control content)
    {
        var group =
            new Border
            {
                Child = content
            };
        group.Classes.Add(
            "lumine-settings-group");
        AutomationProperties.SetName(
            group,
            $"設定グループ {title}");

        var section =
            new StackPanel
            {
                Spacing = LumineDesign.Space8
            };
        AutomationProperties.SetName(
            section,
            $"設定セクション {title}");
        section.Children.Add(
            CreateSectionHeader(
                title,
                description));
        section.Children.Add(group);
        return section;
    }

    private static Border CreateSettingsDivider()
    {
        var divider = new Border();
        divider.Classes.Add(
            "lumine-settings-divider");
        return divider;
    }

    private static StackPanel CreateSectionHeader(
        string title,
        string description)
    {
        var panel =
            new StackPanel
            {
                Spacing = 3
            };
        panel.Children.Add(
            new TextBlock
            {
                Text = title,
                Foreground = LumineDesign.Foreground,
                FontWeight = FontWeight.SemiBold,
                FontSize = LumineDesign.BodyFontSize
            });
        panel.Children.Add(
            new TextBlock
            {
                Text = description,
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize = LumineDesign.CaptionFontSize,
                TextWrapping = TextWrapping.Wrap
            });
        return panel;
    }

    private static StackPanel CreateField(
        string label,
        Control control)
    {
        if (string.IsNullOrWhiteSpace(
                AutomationProperties.GetName(
                    control)))
        {
            AutomationProperties.SetName(
                control,
                label);
        }

        var panel =
            new StackPanel
            {
                Spacing = 4
            };
        panel.Children.Add(
            new TextBlock
            {
                Text = label,
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize = LumineDesign.CaptionFontSize
            });
        panel.Children.Add(control);
        return panel;
    }

    private static StackPanel CreateFieldWithDescription(
        string label,
        Control control,
        string description)
    {
        var panel =
            new StackPanel
            {
                Spacing = LumineDesign.Space4
            };
        panel.Children.Add(
            CreateField(
                label,
                control));
        panel.Children.Add(
            new TextBlock
            {
                Text = description,
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize =
                    LumineDesign.CaptionFontSize,
                TextWrapping =
                    TextWrapping.Wrap
            });
        return panel;
    }

    private static StackPanel CreateKeyValue(
        string label,
        string value)
    {
        var panel =
            new StackPanel
            {
                Spacing = 2
            };
        panel.Children.Add(
            new TextBlock
            {
                Text = label,
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize = LumineDesign.CaptionFontSize
            });
        panel.Children.Add(
            new TextBlock
            {
                Text = value,
                Foreground = LumineDesign.Foreground,
                FontSize = LumineDesign.CaptionFontSize,
                TextWrapping = TextWrapping.Wrap
            });
        return panel;
    }

    private static Border CreateNotice(
        string title,
        string description,
        IBrush brush)
    {
        var content = CreateCardStack();
        content.Children.Add(
            new TextBlock
            {
                Text = title,
                Foreground = brush,
                FontWeight = FontWeight.SemiBold,
                FontSize = LumineDesign.CaptionFontSize
            });
        content.Children.Add(
            new TextBlock
            {
                Text = description,
                Foreground =
                    LumineDesign.MutedForeground,
                FontSize = LumineDesign.CaptionFontSize,
                TextWrapping = TextWrapping.Wrap
            });
        var notice =
            new Border
            {
                Child = content
            };
        notice.Classes.Add(
            "lumine-settings-notice");
        AutomationProperties.SetName(
            notice,
            title);
        return notice;
    }

    private static TextBlock CreateStatusText() =>
        new()
        {
            Foreground =
                LumineDesign.MutedForeground,
            FontSize = LumineDesign.CaptionFontSize,
            TextWrapping = TextWrapping.Wrap
        };

    private static string DescribeMode(
        ThumbnailStorageMode mode) =>
        mode == ThumbnailStorageMode.PersistentDisk
            ? "再起動後も高速化データを保持"
            : "メモリのみ";

    private static string FormatBytes(
        long bytes)
    {
        const double mib = 1024 * 1024;
        const double gib = mib * 1024;

        return bytes >= (long)gib
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{bytes / gib:0.##} GiB")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{bytes / mib:0} MiB");
    }
}
