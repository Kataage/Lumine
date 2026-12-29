using System.Buffers.Binary;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.App;
using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static class GenerationSearchUiSmoke
{
    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Generation search UI #833: " + detail);
    }

    // Same valid PNG pixel payload as #821's actual reader fixture.
    // Replace metadata only, retaining the original IHDR, IDAT and IEND.
    private const string BasePng = "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAimlUWHRwYXJhbWV0ZXJzAAEAAAB4nHs2femzOWterJqno1CQX1RSlJhZwuWXmp5YklmWqlBQlJ9bUGKlkJRTWsQVXJJaUGylYGSqoxCcmFuQk1pkpeBaCqR0FJzd3BWKkxNzUq0UzIGyqakpVgqGFiYmZuYmJgbmxuYGlqamhmaGIJ2ZVUBFFhUWAOCRJ91BXAbqAAAAFElEQVR4nGNMMeJiwAaYsIoOWgkAgyIAsJ2y/WAAAAAASUVORK5CYII=";
    private const string Graph = """
        {
          "ck":{"class_type":"CheckpointLoaderSimple","inputs":{"ckpt_name":"folder/base.safetensors"}},
          "l1":{"class_type":"LoraLoader","inputs":{"model":["ck",0],"clip":["ck",1],"lora_name":"a/style.safetensors","strength_model":0.8,"strength_clip":-0.2}},
          "l2":{"class_type":"LoraLoaderModelOnly","inputs":{"model":["l1",0],"lora_name":"b/style.safetensors","strength_model":0}},
          "p":{"class_type":"CLIPTextEncode","inputs":{"text":"日本語, portrait","clip":["l1",1]}},
          "p2":{"class_type":"CLIPTextEncode","inputs":{"text":"blue sky","clip":["ck",1]}},
          "pc":{"class_type":"ConditioningCombine","inputs":{"conditioning_1":["p",0],"conditioning_2":["p2",0]}},
          "n":{"class_type":"CLIPTextEncode","inputs":{"text":"blur","clip":["ck",1]}},
          "unused":{"class_type":"CLIPTextEncode","inputs":{"text":"unconnected","clip":["ck",1]}},
          "latent":{"class_type":"EmptyLatentImage","inputs":{"width":512,"height":768}},
          "s":{"class_type":"KSampler","inputs":{"model":["l2",0],"positive":["pc",0],"negative":["n",0],"latent_image":["latent",0],"seed":18446744073709551615,"steps":25,"cfg":7.5,"sampler_name":"euler","scheduler":"normal","denoise":1}},
          "d":{"class_type":"VAEDecode","inputs":{"samples":["s",0],"vae":["ck",2]}},
          "save":{"class_type":"SaveImage","inputs":{"images":["d",0],"filename_prefix":"x"}}
        }
        """;
    private const string Advanced = """
        ,"s2":{"class_type":"KSamplerAdvanced","inputs":{"model":["ck",0],"positive":["p2",0],"negative":["n",0],"latent_image":["s",0],"noise_seed":42,"add_noise":"disable","steps":30,"cfg":5,"sampler_name":"euler","scheduler":"normal","start_at_step":10,"end_at_step":30,"return_with_leftover_noise":"disable"}}
        """;

    private static byte[] Png(string? keyword = null, string? value = null, string? workflow = null)
    {
        byte[] source = Convert.FromBase64String(BasePng);
        using var output = new MemoryStream();
        output.Write(source, 0, 8);
        int offset = 8;
        while (offset < source.Length)
        {
            int length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(offset, 4)));
            string kind = Encoding.ASCII.GetString(source, offset + 4, 4);
            if (kind == "IDAT" && (keyword is not null || workflow is not null))
            {
                void AddText(string key, string? text)
                {
                // Uncompressed UTF-8 iTXt: keyword, flag, method, empty
                // language and translated keyword, then actual text.
                var data = Encoding.UTF8.GetBytes(key + "\0\0\0\0\0" + text);
                var chunk = new byte[12 + data.Length];
                BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
                Encoding.ASCII.GetBytes("iTXt").CopyTo(chunk, 4);
                data.CopyTo(chunk, 8);
                uint crc = uint.MaxValue;
                foreach (byte b in chunk.AsSpan(4, 4 + data.Length))
                {
                    crc ^= b;
                    for (int bit = 0; bit < 8; bit++)
                        crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
                }
                BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), ~crc);
                output.Write(chunk);
                }
                if (keyword is not null) AddText(keyword, value);
                if (workflow is not null) AddText("workflow", workflow);
                keyword = null;
                workflow = null;
            }
            if (kind != "iTXt") output.Write(source, offset, length + 12);
            offset += length + 12;
        }
        return output.ToArray();
    }

    private static Button FindButton(Window window, string label) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == label);

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetName(c) == name);

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    // An IsVisible flag or a routed Click alone does not establish that a
    // command can actually be reached inside the clipped Inspector viewport.
    // Scroll the mounted real control, then test the common presenter bounds.
    private static void CaptureReuseCommands(Window window, Action<Window, string> capture,
        string name, params Control[] commands)
    {
        Require(commands.Length > 0, "reuse evidence commands");
        var presenter = commands[0].GetVisualAncestors().OfType<ScrollContentPresenter>().FirstOrDefault()
            ?? throw new InvalidOperationException("Reuse scroll presenter missing.");
        var scroll = presenter.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault()
            ?? throw new InvalidOperationException("Reuse scroll owner missing.");
        commands[^1].BringIntoView();
        // BringIntoView can schedule deferred layout, and status text may
        // change the content extent after a command completes. Flush real
        // layout/render, then explicitly align the whole command group.
        void SettleLayout()
        {
            for (int pass = 0; pass < 3; pass++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
        }
        SettleLayout();
        bool Contained(Control command)
        {
            var point = command.TranslatePoint(new Point(0, 0), presenter);
            return command.IsVisible && command.IsEnabled &&
                command.Bounds.Width > 0 && command.Bounds.Height > 0 &&
                command.GetVisualAncestors().Contains(presenter) &&
                point is { } pos && pos.X >= -1 && pos.Y >= -1 &&
                pos.X + command.Bounds.Width <= presenter.Bounds.Width + 1 &&
                pos.Y + command.Bounds.Height <= presenter.Bounds.Height + 1;
        }
        // Align the union, not one child. On the prior run the trailing
        // handoff button remained 19 DIP below the 484 DIP viewport.
        // Derive the target from actual geometry; never enlarge the
        // window or relax containment to make evidence pass.
        for (int attempt = 0; attempt < 3 && !commands.All(Contained); attempt++)
        {
            var positions = commands.Select(command =>
                command.TranslatePoint(new Point(0, 0), presenter)
                ?? throw new InvalidOperationException("Reuse command detached.")).ToArray();
            double top = positions.Min(pos => pos.Y);
            double bottom = commands.Select((command, index) =>
                positions[index].Y + command.Bounds.Height).Max();
            double height = presenter.Bounds.Height;
            Require(bottom - top <= height + 1,
                $"reuse command group exceeds viewport: {name}, group={bottom-top}, viewport={height}");
            double delta = bottom > height ? bottom - height + 2 :
                top < 0 ? top - 2 : 0;
            if (top - delta < -1) delta = top;
            double maxOffset = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
            scroll.Offset = new Vector(scroll.Offset.X,
                Math.Clamp(scroll.Offset.Y + delta, 0, maxOffset));
            SettleLayout();
        }
        foreach (var command in commands)
        {
            var pos = command.TranslatePoint(new Point(0, 0), presenter);
            Require(Contained(command),
                $"reuse command clipped: {name}/{AutomationProperties.GetName(command)} pos={pos} bounds={command.Bounds} viewport={presenter.Bounds}");
        }
        capture(window, name);
    }

    internal static async Task RunAsync(string parent, Action<Window, string> capture)
    {
        var root = Path.Combine(parent, "generation-ui-833");
        var libraryRoot = Path.Combine(root, "images");
        var otherRoot = Path.Combine(root, "other");
        Directory.CreateDirectory(libraryRoot);
        Directory.CreateDirectory(otherRoot);
        var paths = AppDataPaths.FromRoot(Path.Combine(root, "data"));
        var multi = Graph.TrimEnd()[..^1].Replace("\"samples\":[\"s\",0]", "\"samples\":[\"s2\",0]", StringComparison.Ordinal) + Advanced + "}";
        string flat = "flat portrait, <lora:folder/style:0.6>\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: 7, Size: 8x8, Model: folder/flat.safetensors, Model hash: abc123";
        // Real PNG carries the UI and API artifacts independently. The
        // small UI graph is declared metadata, not proof it generated pixels.
        const string workflow = """
            {"last_node_id":1,"last_link_id":0,"nodes":[{"id":1,"type":"CLIPTextEncode","pos":[0,0],"size":[320,140],"flags":{},"order":0,"mode":0,"inputs":[],"outputs":[],"properties":{},"widgets_values":["日本語"]}],"links":[],"groups":[],"config":{},"extra":{},"version":0.4}
            """;
        var files = new Dictionary<string, byte[]>
        {
            ["multi.png"] = Png("prompt", multi, workflow),
            ["flat.png"] = Png("parameters", flat),
            ["missing.png"] = Png(),
            ["pending.png"] = Png("parameters", flat),
            ["partial.png"] = Png("prompt", Graph.Replace("\"class_type\":\"ConditioningCombine\"", "\"class_type\":\"UnknownCustom\"", StringComparison.Ordinal))
        };
        foreach (var item in files) File.WriteAllBytes(Path.Combine(libraryRoot, item.Key), item.Value);
        File.WriteAllBytes(Path.Combine(otherRoot, "other.png"), Png());
        var previousSetting = Environment.GetEnvironmentVariable("LUMINE_GENERATION_INGESTION");
        // This scenario owns controlled publication; do not race the default
        // ingestion worker. Its normal activation has separate existing tests.
        Environment.SetEnvironmentVariable("LUMINE_GENERATION_INGESTION", "0");
        var window = new MainWindow(paths, CoreResourcePolicy.Default) { Width = 1024, Height = 720 };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window.Show();
            await window.OpenLibraryAsync(libraryRoot);
            var runtime = window.CurrentRuntime ?? throw new InvalidOperationException("fixture runtime missing");
            var shell = window.CurrentShell ?? throw new InvalidOperationException("fixture shell missing");
            var browse = window.BrowseControlsForSmoke ?? throw new InvalidOperationException("fixture Browse missing");
            Require(runtime.AssetCount == files.Count, "initial real scan");
            var repository = new LibraryRepository(new LibraryDatabase(paths.DatabasePath));
            var coordinator = new GenerationMetadataCoordinator(repository);
            async Task Publish(string name)
            {
                var parsed = await coordinator.LoadAsync(runtime.Library.Id, name);
                Require(parsed.Status == GenerationMetadataLoadStatus.Stored && parsed.Document is not null, "real PNG parse: " + name);
                Require(await repository.PublishGenerationSearchAsync(parsed.Document!.Source, name) == GenerationSearchPublishOutcome.Published,
                    "real PNG projection: " + name);
            }
            foreach (var name in files.Keys.Where(name => name != "pending.png")) await Publish(name);

            // Mounted Inspector, real PNG/cache, actual command routing.
            // Replace only clipboard/file picker, not metadata or file I/O.
            long reuseIndex = -1;
            for (long i = 0; i < runtime.AssetCount; i++)
                if ((await runtime.ViewerSession.GetAssetAsync(i)).RelativePath == "flat.png") reuseIndex = i;
            Require(reuseIndex >= 0, "reuse fixture index");
            shell.GridViewer.SelectAsset(reuseIndex);
            await shell.ShowContextDetailAsync();
            shell.ContextDetail.SelectTabForSmoke(3);
            Dispatcher.UIThread.RunJobs();
            var reusePanel = shell.ContextDetail.GenerationReuseForSmoke;
            Require(!reusePanel.CopyEnabledForSmoke && !reusePanel.SaveEnabledForSmoke,
                "no implicit reuse acquisition");
            Named<ComboBox>(window, "再利用するデータ形式").SelectedIndex = 2;
            Click(FindButton(window, "生成データを確認"));
            await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
            Require(reusePanel.CopyEnabledForSmoke && reusePanel.SaveEnabledForSmoke,
                "actual real Forge raw data ready");
            string? copied = null;
            reusePanel.ClipboardForSmoke = (payload, token) =>
            {
                token.ThrowIfCancellationRequested();
                Require(Dispatcher.UIThread.CheckAccess(), "clipboard dispatcher ownership");
                copied = payload.Text;
                return Task.FromResult(true);
            };
            Click(FindButton(window, "生成データをコピー"));
            await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
            Require(copied == flat && reusePanel.StatusForSmoke == "原文をコピーしました。",
                "exact original clipboard payload");
            string reuseOutput = Path.Combine(root, "制作再利用.txt");
            reusePanel.DestinationForSmoke = _ => Task.FromResult<string?>(reuseOutput);
            Click(FindButton(window, "生成データを書き出す"));
            await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
            Require(File.ReadAllBytes(reuseOutput).SequenceEqual(Encoding.UTF8.GetBytes(flat)),
                "actual output preserves raw text");
            window.SetNavigationPaneVisibleForSmoke(false);
            Dispatcher.UIThread.RunJobs();
            var reuseKind = Named<ComboBox>(window, "再利用するデータ形式");
            CaptureReuseCommands(window, capture, "inspector-generation-reuse", reuseKind,
                FindButton(window, "生成データを確認"), FindButton(window, "生成データをコピー"),
                FindButton(window, "生成データを書き出す"));
            async Task CheckPrompt(int index, string expected)
            {
                reuseKind.SelectedIndex = index;
                Click(FindButton(window, "生成データを確認"));
                await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
                Require(reusePanel.CopyEnabledForSmoke && reusePanel.StatusForSmoke.Contains("抽出プロンプト", StringComparison.Ordinal),
                    "real extracted prompt ready");
                Click(FindButton(window, "生成データをコピー"));
                await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
                Require(copied == expected && reusePanel.StatusForSmoke == "抽出プロンプトをコピーしました。",
                    "real extracted prompt copy");
            }
            await CheckPrompt(3, "flat portrait, <lora:folder/style:0.6>");
            await CheckPrompt(4, "blur");
            string promptOutput = Path.Combine(root, "負のプロンプト.txt");
            reusePanel.DestinationForSmoke = _ => Task.FromResult<string?>(promptOutput);
            Click(FindButton(window, "生成データを書き出す"));
            await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
            Require(File.ReadAllBytes(promptOutput).SequenceEqual(Encoding.UTF8.GetBytes("blur")),
                "prompt text export");
            Console.WriteLine("[reuse-839-mounted-prompts] real Forge positive and negative copy/export passed");
            string editingPath = Path.Combine(root, "編集用画像.png");
            reusePanel.EditingDestinationForSmoke = _ => Task.FromResult<string?>(editingPath);
            Click(FindButton(window, "CLIP STUDIO用に画像を複製"));
            await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
            Require(File.ReadAllBytes(editingPath).SequenceEqual(files["flat.png"]) &&
                reusePanel.StatusForSmoke.Contains("複製を保存しました。", StringComparison.Ordinal),
                "mounted editing copy byte-for-byte");
            reusePanel.EditingDestinationForSmoke = null;
            Require(reusePanel.EditingFolderEnabledForSmoke, "folder handoff only after actual copy");
            int folderCalls = 0;
            reusePanel.EditingFolderForSmoke = directory =>
            {
                Require(directory.FullName == Path.GetFullPath(root), "only actual copy directory handed off");
                folderCalls++;
                return Task.FromResult(true);
            };
            Click(FindButton(window, "複製の保存先を開く"));
            await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
            Require(folderCalls == 1 && reusePanel.StatusForSmoke.Contains("保存先を開きました。", StringComparison.Ordinal),
                "mounted folder-only handoff");
            CaptureReuseCommands(window, capture, "inspector-editing-copy-handoff",
                FindButton(window, "CLIP STUDIO用に画像を複製"), FindButton(window, "複製の保存先を開く"));
            Console.WriteLine("[reuse-839-visual-commands] both reuse command groups fully contained in the mounted scroll viewport");
            Console.WriteLine("[reuse-839-mounted-editing-copy] real image copy, explicit destination and original preserved passed");
            var pickerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pickerRelease = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            reusePanel.DestinationForSmoke = _ => { pickerEntered.TrySetResult(); return pickerRelease.Task; };
            Click(FindButton(window, "生成データを書き出す"));
            var oldReuse = reusePanel.LastOperationForSmoke!;
            await pickerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            shell.HideContextDetail();
            string cancelledOutput = Path.Combine(root, "stale-reuse.txt");
            pickerRelease.TrySetResult(cancelledOutput);
            await oldReuse.WaitAsync(TimeSpan.FromSeconds(10));
            Require(!File.Exists(cancelledOutput) && !reusePanel.CopyEnabledForSmoke &&
                !reusePanel.EditingFolderEnabledForSmoke,
                "hidden Inspector cannot publish stale picker result or open previous folder");
            reusePanel.EditingFolderForSmoke = null;

            long graphIndex = -1;
            for (long i = 0; i < runtime.AssetCount; i++)
                if ((await runtime.ViewerSession.GetAssetAsync(i)).RelativePath == "multi.png") graphIndex = i;
            Require(graphIndex >= 0, "graph fixture index");
            shell.GridViewer.SelectAsset(graphIndex);
            await shell.ShowContextDetailAsync();
            shell.ContextDetail.SelectTabForSmoke(3);
            Dispatcher.UIThread.RunJobs();
            var graphKind = Named<ComboBox>(window, "再利用するデータ形式");
            async Task CheckGraph(int index, string expected, string name)
            {
                graphKind.SelectedIndex = index;
                Click(FindButton(window, "生成データを確認"));
                await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
                Require(reusePanel.CopyEnabledForSmoke && reusePanel.SaveEnabledForSmoke, "graph available: " + name);
                Click(FindButton(window, "生成データをコピー"));
                await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
                Require(copied == expected, "exact independent graph copy: " + name);
                string output = Path.Combine(root, name);
                reusePanel.DestinationForSmoke = _ => Task.FromResult<string?>(output);
                Click(FindButton(window, "生成データを書き出す"));
                await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
                Require(File.ReadAllBytes(output).SequenceEqual(Encoding.UTF8.GetBytes(expected)),
                    "exact independent graph file: " + name);
            }
            await CheckGraph(0, workflow, "編集ワークフロー.json");
            await CheckGraph(1, multi, "APIグラフ.json");
            graphKind.SelectedIndex = 3;
            Click(FindButton(window, "生成データを確認"));
            await reusePanel.LastOperationForSmoke!.WaitAsync(TimeSpan.FromSeconds(10));
            Require(!reusePanel.CopyEnabledForSmoke && reusePanel.StatusForSmoke.Contains("複数", StringComparison.Ordinal),
                "multiple graph stages never silently choose a prompt");
            Require(File.ReadAllBytes(Path.Combine(libraryRoot, "multi.png")).SequenceEqual(files["multi.png"]),
                "graph source unchanged");
            shell.HideContextDetail();
            Console.WriteLine("[reuse-839-mounted-comfy] real PNG independent UI/API exact copy/export and ambiguous prompt refusal passed");
            reusePanel.ClipboardForSmoke = null;
            reusePanel.DestinationForSmoke = null;
            shell.GridViewer.ClearSelection();
            Require(File.ReadAllBytes(Path.Combine(libraryRoot, "flat.png")).SequenceEqual(files["flat.png"]),
                "source unchanged by mounted reuse");
            Console.WriteLine("[reuse-839-mounted] demand read, exact clipboard callback/export, hide during picker and original preserved passed");


            GenerationSearchSelection Select(GenerationSearchQuery? query = null, GenerationSearchCoverage? coverage = null)
            {
                var draft = GenerationSearchDraft.FromApplied(query, coverage);
                Require(draft.TryBuild(out var selection, out _), "fixture query valid");
                return selection!;
            }
            async Task Names(params string[] expected)
            {
                Require(ReferenceEquals(window.CurrentShell, shell), "in-place shell");
                Require(runtime.AssetCount == expected.Length, $"count {runtime.AssetCount}, expected {expected.Length}: {string.Join(",", expected)}");
                var names = new List<string>();
                for (int i = 0; i < runtime.AssetCount; i++)
                    names.Add((await runtime.ViewerSession.GetAssetAsync(i)).RelativePath);
                Require(names.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)), "exact Viewer membership");
            }
            async Task Apply(GenerationSearchSelection selection, params string[] expected)
            {
                await browse.SetGenerationForSmokeAsync(selection);
                await Names(expected);
            }

            // Invoke the actual editor owner and route real Button.Click
            // events. Invalid Seed must not close the modal or run a query.
            var edit = browse.EditGenerationForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            var dialog = browse.GenerationDialogForSmoke ?? throw new InvalidOperationException("editor missing");
            Click(FindButton(dialog, "OR グループを追加"));
            Dispatcher.UIThread.RunJobs();
            Named<ComboBox>(dialog, "検索項目").SelectedIndex = 4;
            Named<TextBox>(dialog, "検索値").Text = "01";
            Click(FindButton(dialog, "検索を適用"));
            Require(!edit.IsCompleted && dialog.IsVisible && runtime.AssetCount == files.Count,
                "invalid seed must remain editable without query");
            var validation = Named<TextBlock>(dialog, "検索条件の入力エラー");
            Require(validation.IsVisible && !string.IsNullOrWhiteSpace(validation.Text), "localized validation");
            Named<TextBox>(dialog, "検索値").Text = "7";
            Dispatcher.UIThread.RunJobs();
            Require(!validation.IsVisible && string.IsNullOrEmpty(validation.Text),
                "editing the invalid value clears stale validation feedback");
            // Narrow owner: scroll body and fixed reachable footer.
            // MainWindow's normal minimum is 900x600. Resize the actual
            // modal inside that owner rather than assuming a smaller owner.
            window.Width = 900; window.Height = 600;
            Dispatcher.UIThread.RunJobs();
            dialog.Width = 500; dialog.Height = 400;
            Dispatcher.UIThread.RunJobs();
            var apply = FindButton(dialog, "検索を適用");
            var origin = apply.TranslatePoint(new Point(0, 0), dialog);
            Require(origin is { } p && p.X >= 0 && p.Y >= 0
                && p.X + apply.Bounds.Width <= dialog.Bounds.Width + 1
                && p.Y + apply.Bounds.Height <= dialog.Bounds.Height + 1,
                "narrow dialog Apply within client bounds");
            foreach (string label in new[] { "検索を適用", "キャンセル", "生成条件を解除" })
            {
                var action = FindButton(dialog, label);
                var topLeft = action.TranslatePoint(new Point(0, 0), dialog);
                Require(topLeft is { } pos && pos.X >= 0 && pos.Y >= 0
                    && pos.X + action.Bounds.Width <= dialog.Bounds.Width + 1
                    && pos.Y + action.Bounds.Height <= dialog.Bounds.Height + 1,
                    "narrow footer action: " + label);
            }
            Require(apply.Focus(), "Apply keyboard focus");
            capture(dialog, "generation-search-editor-narrow");
            Click(apply);
            await edit.WaitAsync(TimeSpan.FromSeconds(10));
            await Names("flat.png");
            window.Width = 1024; window.Height = 720;

            var seed42 = new GenerationSearchTerm(GenerationSearchField.Seed, "42");
            var jp = new GenerationSearchTerm(GenerationSearchField.Positive, "日本", GenerationSearchMatch.Contains);
            var same = new GenerationSearchQuery([[seed42, jp]]);
            await Apply(Select(same));
            Require(shell.IsNoMatchStateVisibleForSmoke, "typed no-match surface");
            // The compact Library rail can intentionally show an overlay.
            // Capture the uncovered No Match surface, not an obscured view.
            window.SetNavigationPaneVisibleForSmoke(false);
            Dispatcher.UIThread.RunJobs();
            Require(!window.IsNavigationPaneVisibleForSmoke, "no-match evidence not obscured by navigation");
            capture(window, "generation-search-indexed-no-match");
            await Apply(Select(same with { SameStage = false }), "multi.png");
            var lora = new GenerationSearchTerm(GenerationSearchField.Lora, "a/style.safetensors", Role: "positive_clip");
            // Partial observations can be positive; do not assert unknown
            // fields are false. Explicit status keeps this test independent
            // of partial graph's surviving observations.
            await Apply(Select(new GenerationSearchQuery([[lora]], Status: MetadataStatus.Recognized)), "multi.png");
            await Apply(Select(new GenerationSearchQuery([], Status: MetadataStatus.Partial)), "partial.png");
            await Apply(Select(new GenerationSearchQuery([], Status: MetadataStatus.Missing)), "missing.png");
            await Apply(Select(coverage: GenerationSearchCoverage.AwaitingMetadata), "pending.png");

            var seed7 = Select(new GenerationSearchQuery([[new GenerationSearchTerm(GenerationSearchField.Seed, "7")]]));
            await Apply(seed7, "flat.png");
            await Publish("pending.png");
            // Same condition, changed coverage; refresh must actually run.
            await browse.RefreshGenerationForSmokeAsync();
            await Names("flat.png", "pending.png");

            var seed7Term = new GenerationSearchTerm(GenerationSearchField.Seed, "7");
            var absentNegative = new GenerationSearchTerm(GenerationSearchField.Negative, "never-recorded",
                GenerationSearchMatch.Contains, Exclude: true);
            await Apply(Select(new GenerationSearchQuery([[seed7Term, absentNegative]])), "flat.png", "pending.png");
            await Apply(Select(new GenerationSearchQuery([[seed7Term], [seed42]])), "flat.png", "multi.png", "pending.png");
            // Missing has no known negative field; it must not match NOT.
            await Apply(Select(new GenerationSearchQuery([[absentNegative]], Status: MetadataStatus.Missing)));
            await Apply(seed7, "flat.png", "pending.png");
            await browse.ApplyNoMatchRecoveryStateAsync(browse.State with
            { SearchText = "flat", SortOrder = AssetSortOrder.ModifiedOldest });
            await Names("flat.png");
            Require(runtime.CurrentQuery?.SearchText == "flat"
                && runtime.CurrentQuery.SortOrder == AssetSortOrder.ModifiedOldest, "ordinary search and sort retained");
            var clearEdit = browse.EditGenerationForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            Click(FindButton(browse.GenerationDialogForSmoke!, "生成条件を解除"));
            await clearEdit.WaitAsync(TimeSpan.FromSeconds(10));
            await Names("flat.png");
            Require(runtime.CurrentQuery?.Generation is null && runtime.CurrentQuery?.SearchText == "flat",
                "clear generation does not clear ordinary search");
            await browse.ApplyNoMatchRecoveryStateAsync(browse.State with { SearchText = string.Empty });
            await Apply(seed7, "flat.png", "pending.png");
            var cancel = browse.EditGenerationForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            var cancelDialog = browse.GenerationDialogForSmoke!;
            Named<TextBox>(cancelDialog, "検索値").Text = "42";
            Click(FindButton(cancelDialog, "キャンセル"));
            await cancel.WaitAsync(TimeSpan.FromSeconds(10));
            await Names("flat.png", "pending.png");


            // #841 actual Browse dialog, applied query and generation
            // intersection. Explicit fixture tags are catalog-owned, not
            // inferred from the real PNG generation metadata.
            var tagRepo = runtime.CreateSavedSearchRepository();
            var tagAsset = await tagRepo.GetAssetAsync(runtime.Library.Id, "flat.png")
                ?? throw new InvalidOperationException("tag fixture missing");
            await tagRepo.SetAssetTagsAsync(runtime.Library.Id, tagAsset.Id, ["白いシャツ", "white_shirt"]);
            // Explicit import fixture, not a startup action. Two Japanese
            // homonyms remain separate until the user chooses one.
            string dictionaryCsv = Path.Combine(root, "辞書候補.csv");
            File.WriteAllText(dictionaryCsv, "white_shirt,0,10,shirt,白いシャツ\nblouse,0,5,,白いシャツ\n", Encoding.UTF8);
            var dictionary = new TagDictionaryStore(Path.Combine(Path.GetDirectoryName(paths.DatabasePath)!, "tag-dictionary"));
            var tagEdit = browse.EditAssignedTagsForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            var tagDialog = browse.AssignedTagDialogForSmoke!;
            Click(FindButton(tagDialog, "タグ検索を適用"));
            Require(!tagEdit.IsCompleted && Named<TextBlock>(tagDialog, "タグ検索条件の入力エラー").IsVisible,
                "empty assigned tag draft must remain open");
            Named<TextBox>(tagDialog, "付与タグ検索値").Text = "白いシャツ";
            Require(!Named<TextBlock>(tagDialog, "タグ検索条件の入力エラー").IsVisible,
                "editing clears tag validation");
            // The same mounted dialog must keep its footer usable at the
            // compact geometry already required for generation search.
            window.Width = 900; window.Height = 600;
            // The owner SizeChanged handler refits the child. Settle that
            // notification first; otherwise the prior capture was 620x576
            // despite setting 500x400 before the deferred owner resize.
            for (int pass = 0; pass < 3; pass++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            tagDialog.Width = 500; tagDialog.Height = 400;
            void CheckTagFooter841()
            {
                for (int pass = 0; pass < 3; pass++)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }
                Require(Math.Abs(tagDialog.Bounds.Width-500) <= 1 &&
                    Math.Abs(tagDialog.Bounds.Height-400) <= 1,
                    $"assigned tag actual compact client={tagDialog.Bounds.Width}x{tagDialog.Bounds.Height}");
                foreach (string label in new[] { "タグ検索を適用", "キャンセル", "タグ複合条件を解除" })
                {
                    var action = FindButton(tagDialog, label);
                    var pos = action.TranslatePoint(new Point(0, 0), tagDialog);
                    Require(action.IsVisible && action.IsEnabled && action.Bounds.Width > 0 &&
                        action.Bounds.Height > 0 && pos is { } pt && pt.X >= -1 && pt.Y >= -1 &&
                        pt.X + action.Bounds.Width <= tagDialog.Bounds.Width + 1 &&
                        pt.Y + action.Bounds.Height <= tagDialog.Bounds.Height + 1,
                        "assigned tag narrow footer " + label);
                }
            }
            CheckTagFooter841();
            Require(FindButton(tagDialog, "タグ検索を適用").Focus(), "assigned tag Apply keyboard focus");
            capture(tagDialog, "assigned-tag-editor-narrow");
            // Mount the actual manager; replace only the OS picker, not the
            // repository, import, activation, rollback or UI commands.
            Click(FindButton(tagDialog, "辞書の管理…"));
            Dispatcher.UIThread.RunJobs();
            var manager841 = tagDialog.GetVisualDescendants().OfType<TagDictionaryManagementPanel>().Single();
            await manager841.LastOperationForSmoke.WaitAsync(TimeSpan.FromSeconds(10));
            async Task Manage841(string label)
            {
                Click(FindButton(tagDialog, label));
                await manager841.LastOperationForSmoke.WaitAsync(TimeSpan.FromSeconds(10));
                Dispatcher.UIThread.RunJobs();
            }
            manager841.PickFileForSmoke = () => Task.FromResult<string?>(dictionaryCsv);
            Named<TextBox>(tagDialog, "辞書の出典名").Text = "fixture";
            Named<TextBox>(tagDialog, "辞書のリビジョン").Text = "v1";
            Named<TextBox>(tagDialog, "辞書の利用条件・出典の注記").Text = "test only";
            await Manage841("ローカルCSVを選択");
            await Manage841("辞書を検証・プレビュー");
            var reviewed = await dictionary.GetStateAsync();
            Require(reviewed.Active is null && reviewed.Pending?.Snapshot.TagCount == 2 &&
                Named<TextBlock>(tagDialog, "未適用の辞書プレビュー").Text!.Contains(reviewed.Pending.Snapshot.Sha256, StringComparison.Ordinal),
                "actual UI preview leaves active absent and shows exact digest");
            Require(!FindButton(tagDialog, "確認した辞書を有効化").IsEnabled, "explicit review required");
            void Confirm841(string prefix) => tagDialog.GetVisualDescendants().OfType<CheckBox>().Single(x =>
                x.Content is string label && label.StartsWith(prefix, StringComparison.Ordinal)).IsChecked = true;
            Confirm841("表示された出典");
            CheckTagFooter841();
            CaptureReuseCommands(tagDialog, capture, "tag-dictionary-review-narrow",
                FindButton(tagDialog, "確認した辞書を有効化"));
            CheckTagFooter841();
            await Manage841("確認した辞書を有効化");
            var initial841 = (await dictionary.GetStateAsync()).Active!;
            Require(initial841.Id == reviewed.Pending.Snapshot.Id, "UI activates exact reviewed revision");
            Named<TextBox>(tagDialog, "辞書のリビジョン").Text = "v2";
            await Manage841("辞書を検証・プレビュー");
            Require((await dictionary.GetStateAsync()).Active?.Id == initial841.Id, "update preview preserves active");
            await Manage841("未適用の辞書を破棄");
            Require((await dictionary.GetStateAsync()).Pending is null, "UI discard");
            await Manage841("辞書を検証・プレビュー");
            Confirm841("表示された出典");
            await Manage841("確認した辞書を有効化");
            Require((await dictionary.GetStateAsync()).Active?.Source.Revision == "v2", "UI updates revision");
            Require(!FindButton(tagDialog, "以前の辞書に戻す").IsEnabled, "rollback needs explicit review");
            Confirm841("表示された以前");
            await Manage841("以前の辞書に戻す");
            Require((await dictionary.GetStateAsync()).Active?.Id == initial841.Id, "UI reviewed rollback");
            await Names("flat.png", "pending.png");
            // Deterministic late picker completion: the real manager is
            // removed while the OS picker stand-in is awaiting a result.
            // Releasing it must not change the active or pending dictionary.
            var beforeDetach841 = await dictionary.GetStateAsync();
            var latePicker841 = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager841.PickFileForSmoke = () => latePicker841.Task;
            Click(FindButton(tagDialog, "ローカルCSVを選択"));
            var detachedWork841 = manager841.LastOperationForSmoke;
            Require(!detachedWork841.IsCompleted, "picker actually pending before manager close");
            Click(FindButton(tagDialog, "辞書の管理…"));
            Dispatcher.UIThread.RunJobs();
            Require(!tagDialog.GetVisualDescendants().OfType<TagDictionaryManagementPanel>().Any(),
                "manager detached while picker pending");
            latePicker841.SetResult(dictionaryCsv);
            await detachedWork841.WaitAsync(TimeSpan.FromSeconds(10));
            Require(await dictionary.GetStateAsync() == beforeDetach841,
                "late detached picker does not mutate dictionary state");
            Click(FindButton(tagDialog, "辞書の管理…"));
            Dispatcher.UIThread.RunJobs();
            manager841 = tagDialog.GetVisualDescendants().OfType<TagDictionaryManagementPanel>().Single();
            await manager841.LastOperationForSmoke.WaitAsync(TimeSpan.FromSeconds(10));
            Require(Named<TextBlock>(tagDialog, "選択した辞書CSV").Text == "未選択",
                "reopened manager has no stale selected file");
            Click(FindButton(tagDialog, "辞書の管理…"));
            Dispatcher.UIThread.RunJobs();
            Click(FindButton(tagDialog, "辞書でタグを調べる…"));
            Dispatcher.UIThread.RunJobs();
            Click(FindButton(tagDialog, "辞書を検索"));
            var candidates = Named<ListBox>(tagDialog, "辞書の正式タグ候補");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (candidates.Items.Count != 2 && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
            Require(candidates.Items.Count == 2, "dictionary homonyms remain separate candidates");
            Require(Named<TextBox>(tagDialog, "付与タグ検索値").Text == "白いシャツ" &&
                !FindButton(tagDialog, "選択した正式タグを条件に使用").IsEnabled, "lookup does not auto-resolve or change draft");
            // Editing a lookup invalidates its selected result immediately.
            // The draft must not change before explicit candidate selection.
            candidates.SelectedIndex = 0;
            Require(FindButton(tagDialog, "選択した正式タグを条件に使用").IsEnabled, "explicit candidate available");
            CheckTagFooter841();
            CaptureReuseCommands(tagDialog, capture, "tag-dictionary-candidates-narrow",
                candidates, FindButton(tagDialog, "選択した正式タグを条件に使用"));
            var renderedLabel841 = candidates.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t =>
                t.Text?.StartsWith("white_shirt /", StringComparison.Ordinal) == true)
                ?? throw new InvalidOperationException("Dictionary candidate label not realized.");
            var candidateViewport841 = renderedLabel841.GetVisualAncestors().OfType<ScrollContentPresenter>().First();
            var labelPos841 = renderedLabel841.TranslatePoint(new Point(0,0),candidateViewport841);
            Require(renderedLabel841.TextWrapping == Avalonia.Media.TextWrapping.Wrap &&
                renderedLabel841.Bounds.Height > 30 &&
                labelPos841 is { } lp && lp.X >= -1 &&
                lp.X + renderedLabel841.Bounds.Width <= candidateViewport841.Bounds.Width + 1 &&
                renderedLabel841.Text!.Contains("申告別名: shirt",StringComparison.Ordinal) &&
                renderedLabel841.Text.Contains("一致:",StringComparison.Ordinal),
                "rendered candidate full label wraps within list viewport");
            var selectedItem841 = renderedLabel841.GetVisualAncestors().OfType<ListBoxItem>().First();
            var selectedPresenter841 = renderedLabel841.GetVisualAncestors().OfType<ContentPresenter>()
                .First(x=>x.Name=="PART_ContentPresenter");
            Require(selectedItem841.IsSelected &&
                selectedPresenter841.Background is Avalonia.Media.ISolidColorBrush selectedBg841 &&
                (selectedBg841.Color==LumineDesign.InteractionSelectedColor ||
                    selectedBg841.Color==LumineDesign.InteractionSelectedHoverColor ||
                    selectedBg841.Color==LumineDesign.InteractionPressedColor) &&
                renderedLabel841.Foreground is Avalonia.Media.ISolidColorBrush fg841 &&
                fg841.Color==LumineDesign.ForegroundColor &&
                selectedPresenter841.BorderBrush is Avalonia.Media.ISolidColorBrush border841 &&
                border841.Color==LumineDesign.InteractionFocusColor &&
                selectedPresenter841.BorderThickness.Left>=1,
                "selected dictionary row actual presenter uses product contrast and outline");
            Named<TextBox>(tagDialog, "辞書検索語").Text = "not_saved";
            Require(candidates.Items.Count == 0 &&
                !FindButton(tagDialog, "選択した正式タグを条件に使用").IsEnabled &&
                Named<TextBox>(tagDialog, "付与タグ検索値").Text == "白いシャツ",
                "changing lookup clears selected result and keeps tag draft");
            // English match must still show the unmatched Japanese label.
            Named<TextBox>(tagDialog, "辞書検索語").Text = "white_shirt";
            Click(FindButton(tagDialog, "辞書を検索"));
            clock.Restart();
            while (candidates.Items.Count != 1 && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
            Require(candidates.Items.Count == 1 && candidates.Items[0]?.ToString()?.Contains("日本語: 白いシャツ", StringComparison.Ordinal) == true &&
                candidates.Items[0]?.ToString()?.Contains("申告別名: shirt", StringComparison.Ordinal) == true,
                "English lookup shows unmatched Japanese label and reported alias");
            candidates.SelectedIndex = Enumerable.Range(0, candidates.Items.Count).Single(i =>
                candidates.Items[i]?.ToString()?.StartsWith("white_shirt /", StringComparison.Ordinal) == true);
            Click(FindButton(tagDialog, "選択した正式タグを条件に使用"));
            Require(Named<TextBox>(tagDialog, "付与タグ検索値").Text == "white_shirt", "explicit canonical selection");
            Click(FindButton(tagDialog, "タグ検索を適用"));
            await tagEdit.WaitAsync(TimeSpan.FromSeconds(10));
            await Names("flat.png");
            Require(runtime.CurrentQuery?.AssignedTags is not null && runtime.CurrentQuery.Generation is not null,
                "assigned and generation filters compose");
            var tagCancel = browse.EditAssignedTagsForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            Named<TextBox>(browse.AssignedTagDialogForSmoke!, "付与タグ検索値").Text = "not_saved";
            Click(FindButton(browse.AssignedTagDialogForSmoke!, "キャンセル"));
            await tagCancel.WaitAsync(TimeSpan.FromSeconds(10));
            await Names("flat.png");
            var tagClear = browse.EditAssignedTagsForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            Click(FindButton(browse.AssignedTagDialogForSmoke!, "タグ複合条件を解除"));
            await tagClear.WaitAsync(TimeSpan.FromSeconds(10));
            await Names("flat.png", "pending.png");
            Require(runtime.CurrentQuery?.AssignedTags is null && runtime.CurrentQuery?.Generation is not null,
                "clear only assigned conditions");
            await tagRepo.SetAssetTagsAsync(runtime.Library.Id, tagAsset.Id, []);
            window.Width = 1024; window.Height = 720;
            Console.WriteLine("[tag-841-narrow-lifecycle] PASS compact footer/focus, candidate invalidation, late picker detach/reopen and state preservation");
            Console.WriteLine("[tag-841-mounted-editor] PASS actual Browse validation, explicit dictionary homonym selection, apply, generation intersection, cancel and clear");

            // #835 mounted product acceptance: reuse actual parsed PNGs,
            // actual MainWindow modal owner, shared Browse and Viewer.
            // No direct repository mutation substitutes for a UI command
            // except the explicitly simulated external revision conflict.
            async Task<Window> WaitSmartDialog(string title)
            {
                var until=System.Diagnostics.Stopwatch.StartNew();
                while(until.Elapsed<TimeSpan.FromSeconds(15))
                {
                    if(window.SavedSearchDialogForSmoke is {IsVisible:true} modal && modal.Title==title)
                        return modal;
                    await Task.Delay(20);
                }
                throw new InvalidOperationException("Smart folder dialog not shown: "+title);
            }
            async Task FinishSmart(Task operation)
            {
                await operation.WaitAsync(TimeSpan.FromSeconds(20));
                Require(window.SavedSearchDialogForSmoke is null,"smart modal ownership released");
            }
            var createSmart=window.OpenSavedSearchManagerForSmokeAsync();
            var manager=await WaitSmartDialog("スマートフォルダー");
            Named<TextBox>(manager,"スマートフォルダー名").Text="Seed 7 fixture";
            Click(FindButton(manager,"保存して開く"));
            await FinishSmart(createSmart);
            await Names("flat.png","pending.png");
            long smartId=browse.State.SavedSearch?.Summary.Id??throw new InvalidOperationException("saved scope missing");
            Require(runtime.CurrentQuery?.SavedSearch?.Summary.Id==smartId&&runtime.CurrentQuery.Generation is null,
                "saved basis separate from transient query");
            var savedDefinition=(await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!;
            Require(savedDefinition.Query.Generation is not null&&savedDefinition.Summary.Name=="Seed 7 fixture",
                "actual persisted typed condition");

            // #841 use the actual nested saved-condition editor, with the
            // existing real saved scope and actual dictionary candidate UI.
            await tagRepo.SetAssetTagsAsync(runtime.Library.Id,tagAsset.Id,["white_shirt"]);
            async Task<Window> OpenSavedTagChild841(Window owner)
            {
                Click(FindButton(owner,"タグ複合条件を編集…"));
                var clock841=System.Diagnostics.Stopwatch.StartNew();
                while(clock841.Elapsed<TimeSpan.FromSeconds(10))
                {
                    if(owner.OwnedWindows.SingleOrDefault(x=>x.IsVisible&&x.Title=="タグ複合検索") is { } child)
                        return child;
                    await Task.Delay(20);
                }
                throw new InvalidOperationException("saved tag child not shown");
            }
            async Task JoinSavedTagChild841(Window owner)
            {
                var clock841=System.Diagnostics.Stopwatch.StartNew();
                while(owner.OwnedWindows.Any(x=>x.IsVisible)&&clock841.Elapsed<TimeSpan.FromSeconds(10))
                    await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
                Require(!owner.OwnedWindows.Any(x=>x.IsVisible),"saved tag child released");
            }
            void ConfirmSaved841(Window owner)
            {
                owner.GetVisualDescendants().OfType<CheckBox>().Single(x=>
                    x.Content as string=="保存条件を変更する（手動例外は維持）").IsChecked=true;
            }
            var cancelParent841=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"保存条件を編集…"));
            var savedParent841=await WaitSmartDialog("保存条件を編集");
            var child841=await OpenSavedTagChild841(savedParent841);
            Named<TextBox>(child841,"付与タグ検索値").Text="white_shirt";
            Click(FindButton(child841,"タグ検索を適用"));
            await JoinSavedTagChild841(savedParent841);
            Click(FindButton(savedParent841,"キャンセル"));
            await FinishSmart(cancelParent841);
            var canceled841=(await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!;
            Require(canceled841.Summary.Revision==savedDefinition.Summary.Revision&&
                canceled841.Query.AssignedTags is null,"nested apply then parent cancel no persisted change");
            await Names("flat.png","pending.png");

            var saveParent841=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"保存条件を編集…"));
            savedParent841=await WaitSmartDialog("保存条件を編集");
            child841=await OpenSavedTagChild841(savedParent841);
            Named<TextBox>(child841,"付与タグ検索値").Text="白いシャツ";
            Click(FindButton(child841,"辞書でタグを調べる…"));
            Dispatcher.UIThread.RunJobs();
            Click(FindButton(child841,"辞書を検索"));
            var savedCandidates841=Named<ListBox>(child841,"辞書の正式タグ候補");
            var lookup841=System.Diagnostics.Stopwatch.StartNew();
            while(savedCandidates841.Items.Count!=2&&lookup841.Elapsed<TimeSpan.FromSeconds(10)) await Task.Delay(20);
            Require(savedCandidates841.Items.Count==2,"saved editor dictionary homonyms");
            savedCandidates841.SelectedIndex=Enumerable.Range(0,savedCandidates841.Items.Count).Single(i=>
                savedCandidates841.Items[i]?.ToString()?.StartsWith("white_shirt /",StringComparison.Ordinal)==true);
            Click(FindButton(child841,"選択した正式タグを条件に使用"));
            Require(Named<TextBox>(child841,"付与タグ検索値").Text=="white_shirt","saved canonical literal");
            Click(FindButton(child841,"タグ検索を適用"));
            await JoinSavedTagChild841(savedParent841);
            ConfirmSaved841(savedParent841);
            Click(FindButton(savedParent841,"保存条件を更新"));
            await FinishSmart(saveParent841);
            await Names("flat.png");
            var persisted841=(await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!;
            var expected841=new AssignedTagQuery([[new AssignedTagTerm("white_shirt")]]);
            Require(persisted841.Summary.Revision!=savedDefinition.Summary.Revision&&
                AssignedTagEditor.Equivalent(persisted841.Query.AssignedTags,expected841)&&
                persisted841.Query.Generation is not null,"saved canonical exact and existing generation");

            // Model a separately reviewed dictionary replacement that changes
            // the label mapping and no longer contains the saved canonical.
            // This is a fixture change only; previous mounted tests exercise
            // the actual management commands.
            string changedCsv841=Path.Combine(root,"changed-dictionary-841.csv");
            File.WriteAllText(changedCsv841,"blouse,0,9,,白いシャツ\n",Encoding.UTF8);
            var changedPreview841=await dictionary.PrepareNewCsvAsync(changedCsv841,
                new TagDictionarySource("fixture","v3","test only"),await dictionary.GetStateAsync());
            var changedActive841=await dictionary.ActivateAsync(changedPreview841);
            Require(changedActive841.Source.Revision=="v3","replacement dictionary active");
            Require((await dictionary.LookupAsync("white_shirt",TagDictionaryMatch.Exact)).Hits.Count==0,
                "saved literal removed from new dictionary");
            await window.RefreshActiveSavedSearchForSmokeAsync();
            await Names("flat.png");
            var unchanged841=(await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!;
            Require(unchanged841.Summary.Revision==persisted841.Summary.Revision&&
                AssignedTagEditor.Equivalent(unchanged841.Query.AssignedTags,expected841),
                "dictionary update cannot rewrite saved query or revision");

            var cancelChildParent841=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"保存条件を編集…"));
            savedParent841=await WaitSmartDialog("保存条件を編集");
            child841=await OpenSavedTagChild841(savedParent841);
            Require(Named<TextBox>(child841,"付与タグ検索値").Text=="white_shirt",
                "reopened saved editor retains canonical despite dictionary update");
            Named<TextBox>(child841,"付与タグ検索値").Text="blouse";
            Click(FindButton(child841,"キャンセル"));
            await JoinSavedTagChild841(savedParent841);
            child841=await OpenSavedTagChild841(savedParent841);
            Require(Named<TextBox>(child841,"付与タグ検索値").Text=="white_shirt","child cancel preserves parent draft");
            Click(FindButton(child841,"キャンセル"));
            await JoinSavedTagChild841(savedParent841);
            Click(FindButton(savedParent841,"キャンセル"));
            await FinishSmart(cancelChildParent841);
            Require((await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!.Summary.Revision==persisted841.Summary.Revision,
                "nested cancel and reopen no write");
            var undo841=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"名前・条件変更を取り消す"));
            await FinishSmart(undo841);
            await Names("flat.png","pending.png");
            Require((await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!.Query.AssignedTags is null,
                "undo restores original saved condition");
            Require((await dictionary.RollbackReviewedAsync(await dictionary.GetStateAsync()))?.Id==initial841.Id,
                "restore original fixture dictionary");
            await tagRepo.SetAssetTagsAsync(runtime.Library.Id,tagAsset.Id,[]);
            Console.WriteLine("[tag-841-saved-editor] PASS nested draft/cancel, canonical selection, generation intersection, dictionary revision independence, reopen and undo");

            var editSmart=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"保存条件を編集…"));
            var smartEditor=await WaitSmartDialog("保存条件を編集");
            smartEditor.Width=500;smartEditor.Height=400;
            Dispatcher.UIThread.RunJobs();
            Named<TextBox>(smartEditor,"検索語").Text="flat";
            var confirmation=smartEditor.GetVisualDescendants().OfType<CheckBox>().Single(x=>
                x.Content as string=="保存条件を変更する（手動例外は維持）");
            confirmation.IsChecked=true;
            var smartSave=FindButton(smartEditor,"保存条件を更新");
            var smartPos=smartSave.TranslatePoint(new Point(0,0),smartEditor);
            Require(smartPos is { } savePos && savePos.X>=0&&savePos.Y>=0&&
                savePos.X+smartSave.Bounds.Width<=smartEditor.Bounds.Width+1&&
                savePos.Y+smartSave.Bounds.Height<=smartEditor.Bounds.Height+1,"smart editor narrow save bounds");
            Require(smartSave.Focus(),"smart editor keyboard save focus");
            capture(smartEditor,"smart-folder-editor-narrow");
            Click(smartSave);
            await FinishSmart(editSmart);
            await Names("flat.png");
            Require((await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!.Query.SearchText=="flat",
                "direct editor persisted literal");

            var undoEdit=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"名前・条件変更を取り消す"));
            await FinishSmart(undoEdit);
            await Names("flat.png","pending.png");

            // Cancel an actual direct edit: no revision change.
            long beforeCancel=browse.State.SavedSearch!.Summary.Revision;
            var cancelSmart=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"保存条件を編集…"));
            smartEditor=await WaitSmartDialog("保存条件を編集");
            Named<TextBox>(smartEditor,"検索語").Text="not saved";
            Click(FindButton(smartEditor,"キャンセル"));
            await FinishSmart(cancelSmart);
            Require((await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!.Summary.Revision==beforeCancel,
                "cancel editor no write");

            int flatIndex=-1;
            for(int i=0;i<runtime.AssetCount;i++)
                if((await runtime.ViewerSession.GetAssetAsync(i)).RelativePath=="flat.png")flatIndex=i;
            Require(flatIndex>=0,"flat selected for exclusion");
            shell.SelectSavedSearchAssetForSmoke(flatIndex);
            var manual=window.EditSavedSearchOverridesForSmokeAsync();
            var overrideDialog=await WaitSmartDialog("スマートフォルダーの手動指定");
            Click(FindButton(overrideDialog,"手動除外（条件に一致しても除外する）"));
            var preview=await WaitSmartDialog("手動指定の確認");
            Require(Named<ListBox>(preview,"画像ごとの現在の手動指定と変更後").Items.Count==1,
                "one exact selected image preview");
            capture(preview,"smart-folder-override-confirm");
            Click(FindButton(preview,"手動指定を保存"));
            await FinishSmart(manual);
            await Names("pending.png");
            var undoManual=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"手動指定を取り消す"));
            await FinishSmart(undoManual);
            await Names("flat.png","pending.png");

            // External modification intentionally bypasses the UI to
            // verify that stale scope cannot show another revision's data.
            var active=browse.State.SavedSearch!;
            Require((await repository.RenameSavedSearchAsync(runtime.Library.Id,smartId,active.Summary.Revision,
                "externally renamed")).Status==SavedSearchWriteStatus.Applied,"external edit");
            await browse.ApplyNoMatchRecoveryStateAsync(browse.State);
            await Names();
            Require(shell.NoMatchRecoveryLabelForSmoke=="スマートフォルダーを更新","stale scope recovery action");
            await window.RefreshActiveSavedSearchForSmokeAsync();
            await Names("flat.png","pending.png");
            Require(browse.State.SavedSearch?.Summary.Name=="externally renamed","fresh revision displayed");

            var removeSmart=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            manager.GetVisualDescendants().OfType<CheckBox>().Single(x=>
                x.Content as string=="選択したフォルダーを削除する（元画像は残る）").IsChecked=true;
            Click(FindButton(manager,"フォルダーを削除"));
            await FinishSmart(removeSmart);
            Require(browse.State.SavedSearch is null&&await repository.GetSavedSearchAsync(runtime.Library.Id,smartId) is null,
                "delete closes active scope");
            await Names(files.Keys.ToArray());
            var restoreSmart=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitSmartDialog("スマートフォルダー");
            Click(FindButton(manager,"削除を取り消す"));
            await FinishSmart(restoreSmart);
            Require((await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))?.Summary.Name=="externally renamed",
                "restore exact definition");
            Require(browse.State.SavedSearch is null,"restore unrelated does not navigate");

            // Persist an explicit inclusion of a real PNG with no metadata.
            // This must survive both a runtime switch and a fresh window.
            int missingIndex=-1;
            for(int i=0;i<runtime.AssetCount;i++)
                if((await runtime.ViewerSession.GetAssetAsync(i)).RelativePath=="missing.png")missingIndex=i;
            Require(missingIndex>=0,"missing image selection");
            shell.SelectSavedSearchAssetForSmoke(missingIndex);
            var includeSmart=window.EditSavedSearchOverridesForSmokeAsync();
            overrideDialog=await WaitSmartDialog("スマートフォルダーの手動指定");
            Named<ListBox>(overrideDialog,"手動指定の対象スマートフォルダー").SelectedIndex=0;
            Click(FindButton(overrideDialog,"手動追加（条件に一致しなくても含める）"));
            preview=await WaitSmartDialog("手動指定の確認");
            Click(FindButton(preview,"手動指定を保存"));
            await FinishSmart(includeSmart);
            await Names(files.Keys.ToArray());
            Require(browse.State.SavedSearch is null,"manual inclusion in another scope does not navigate");
            long persistedRevision=(await repository.GetSavedSearchAsync(runtime.Library.Id,smartId))!.Summary.Revision;
            // Leave original #833 fixture in its previous state.
            await Apply(seed7,"flat.png","pending.png");
            Console.WriteLine("[smart-835-mounted] real PNG saved typed basis, direct editor/narrow focus/cancel, definition Undo, manual exclusion/preview/Undo, stale recovery, delete/restore passed");

            // Supersede an actual mounted transaction after Prepare but
            // before read; latest query must own the final visible Viewer.
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.BrowseBeforeReadForSmokeAsync = async token =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
            };
            var first = browse.SetGenerationForSmokeAsync(Select(same));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            window.BrowseBeforeReadForSmokeAsync = null;
            var latest = browse.SetGenerationForSmokeAsync(seed7);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(!latest.IsCompleted, "latest waits for mandatory recovery");
            release.TrySetResult();
            await Task.WhenAll(first, latest).WaitAsync(TimeSpan.FromSeconds(10));
            await Names("flat.png", "pending.png");

            // Switch while a real session has already been published.
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var swapped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.BrowseAfterSwapForSmokeAsync = async () =>
            {
                swapped.TrySetResult();
                await release.Task;
            };
            var old = browse.EditGenerationForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            var switchingDialog = browse.GenerationDialogForSmoke
                ?? throw new InvalidOperationException("switching editor missing");
            Named<TextBox>(switchingDialog, "検索値").Text = "42";
            Click(FindButton(switchingDialog, "検索を適用"));
            await swapped.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(browse.GenerationDialogForSmoke is null && !switchingDialog.IsVisible,
                "closed editor released ownership before asynchronous Viewer transaction");
            window.BrowseAfterSwapForSmokeAsync = null;
            var switchTask = window.OpenLibraryAsync(otherRoot);
            Require(!switchTask.IsCompleted, "switch must join committed rebind");
            release.TrySetResult();
            await Task.WhenAll(old, switchTask).WaitAsync(TimeSpan.FromSeconds(20));
            Require(window.CurrentRuntime is { } other && other.LibraryRoot == otherRoot
                && other.AssetCount == 1 && other.CurrentQuery?.Generation is null
                && window.BrowseControlsForSmoke?.State.Generation is null,
                "retired query cannot contaminate new library");
            foreach (var item in files)
                Require(File.ReadAllBytes(Path.Combine(libraryRoot, item.Key)).SequenceEqual(item.Value), "source unchanged");
            // Shutdown must also wait for a prepared mounted Browse task.
            var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.BrowseBeforeReadForSmokeAsync = async token =>
            {
                using var registration = token.Register(() => closeCancelled.TrySetResult());
                closeEntered.TrySetResult();
                await release.Task;
            };
            var closingQuery = window.BrowseControlsForSmoke!.SetGenerationForSmokeAsync(seed7);
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            window.Close();
            await closeCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(!closed.Task.IsCompleted && window.IsVisible, "close waits for query recovery");
            release.TrySetResult();
            await closingQuery.WaitAsync(TimeSpan.FromSeconds(10));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Console.WriteLine("[metadata-833-mounted] PNG reader/projection -> actual dialog/Browse/Viewer; exact membership, AND/OR/NOT, scope, pending/Missing, refresh, ordinary filter, clear/cancel, narrow footer, supersede, switch and close passed");
            await VerifySmartRestartAsync(paths,libraryRoot,otherRoot,smartId,persistedRevision,files);
        }
        finally
        {
            window.BrowseBeforeReadForSmokeAsync = null;
            window.BrowseAfterSwapForSmokeAsync = null;
            release.TrySetResult();
            if (window.IsVisible) window.Close();
            try { await closed.Task.WaitAsync(TimeSpan.FromSeconds(20)); }
            finally { Environment.SetEnvironmentVariable("LUMINE_GENERATION_INGESTION", previousSetting); }
        }
    }

    // A genuinely new MainWindow and CoreViewerRuntime using the same on-disk
    // catalog after the first window has closed and joined its work.
    // The test host remains the same process, not a process-relaunch claim.
    private static async Task VerifySmartRestartAsync(AppDataPaths paths,string libraryRoot,string otherRoot,
        long smartId,long revision,IReadOnlyDictionary<string,byte[]> files)
    {
        LibraryDatabase.ClearPools();
        var window=new MainWindow(paths,CoreResourcePolicy.Default){Width=1024,Height=720};
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed+=(_,_)=>closed.TrySetResult();
        var repository=new LibraryRepository(new LibraryDatabase(paths.DatabasePath));
        async Task<Window> WaitDialog(string title)
        {
            var clock=System.Diagnostics.Stopwatch.StartNew();
            while(clock.Elapsed<TimeSpan.FromSeconds(15))
            {
                if(window.SavedSearchDialogForSmoke is {IsVisible:true} modal&&modal.Title==title)
                    return modal;
                await Task.Delay(20);
            }
            throw new InvalidOperationException("Smart lifecycle dialog not shown: "+title);
        }
        async Task Finish(Task task)
        {
            await task.WaitAsync(TimeSpan.FromSeconds(20));
            Require(window.SavedSearchDialogForSmoke is null,"lifecycle modal released");
        }
        async Task Names(params string[] expected)
        {
            var runtime=window.CurrentRuntime??throw new InvalidOperationException("restart runtime missing");
            Require(runtime.AssetCount==expected.Length,"restart exact count");
            var names=new List<string>();
            for(int i=0;i<runtime.AssetCount;i++)
                names.Add((await runtime.ViewerSession.GetAssetAsync(i)).RelativePath);
            Require(names.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)),
                "restart exact Viewer membership");
        }
        Button SidebarButton(string label)
        {
            var nav=window.NavigationContentForSmoke??throw new InvalidOperationException("folder navigation missing");
            return nav.GetVisualDescendants().OfType<Button>().Single(x=>x.Content as string==label);
        }
        try
        {
            window.Show();
            await window.OpenLibraryAsync(libraryRoot).WaitAsync(TimeSpan.FromSeconds(30));
            long libraryId=window.CurrentRuntime!.Library.Id;
            await Names(files.Keys.ToArray());
            Require(window.BrowseControlsForSmoke!.State.SavedSearch is null,"no automatic restore of transient scope");

            // Lazy sidebar: no list before explicit request; use actual
            // controls and real Click events, selection alone is inert.
            window.NavigateForSmoke("フォルダー");
            Dispatcher.UIThread.RunJobs();
            var load=SidebarButton("保存済み一覧を表示");
            Click(load);
            await Finish(window.SavedSearchOperationForSmoke);
            Dispatcher.UIThread.RunJobs();
            var nav=window.NavigationContentForSmoke!;
            var list=nav.GetVisualDescendants().OfType<ListBox>().Single(x=>
                AutomationProperties.GetName(x)=="サイドバーのスマートフォルダー一覧");
            Require(list.Items.Count==1,"one persisted sidebar item");
            list.SelectedIndex=0;
            await Names(files.Keys.ToArray());
            Click(SidebarButton("選択したスマートフォルダーを開く"));
            await Finish(window.SavedSearchOperationForSmoke);
            await Names("flat.png","pending.png","missing.png");
            Require(window.BrowseControlsForSmoke!.State.SavedSearch?.Summary is { } summary&&
                summary.Id==smartId&&summary.Revision==revision,"saved revision and scope survived close");
            var persisted=(await repository.GetSavedSearchAsync(libraryId,smartId))!;
            Require(persisted.Query.Generation is not null&&persisted.Summary.Name=="externally renamed",
                "saved typed definition after fresh window");

            // Old in-memory Undo receipts must not appear on restart.
            var openManager=window.OpenSavedSearchManagerForSmokeAsync();
            var manager=await WaitDialog("スマートフォルダー");
            Require(!manager.GetVisualDescendants().OfType<Button>().Any(b=>
                b.Content as string is "手動指定を取り消す" or "名前・条件変更を取り消す"),
                "no stale receipt after close");
            Click(FindButton(manager,"閉じる"));
            await Finish(openManager);

            async Task<int> MissingIndex()
            {
                var runtime=window.CurrentRuntime!;
                for(int i=0;i<runtime.AssetCount;i++)
                    if((await runtime.ViewerSession.GetAssetAsync(i)).RelativePath=="missing.png")return i;
                throw new InvalidOperationException("missing included asset not found");
            }
            window.CurrentShell!.SelectSavedSearchAssetForSmoke(await MissingIndex());
            var automatic=window.EditSavedSearchOverridesForSmokeAsync();
            var modal=await WaitDialog("スマートフォルダーの手動指定");
            Click(FindButton(modal,"自動分類に戻す（手動指定を解除）"));
            var confirmation=await WaitDialog("手動指定の確認");
            var rows=Named<ListBox>(confirmation,"画像ごとの現在の手動指定と変更後");
            Require(rows.Items.Count==1&&rows.Items[0]?.ToString()?.Contains("手動追加 → 自動分類",StringComparison.Ordinal)==true,
                "persisted manual state shown before clear");
            Click(FindButton(confirmation,"キャンセル"));
            await Finish(automatic);
            await Names("flat.png","pending.png","missing.png");
            Require((await repository.GetSavedSearchAsync(libraryId,smartId))!.Summary.Revision==revision,
                "cancel preview preserves revision");

            window.CurrentShell!.SelectSavedSearchAssetForSmoke(await MissingIndex());
            automatic=window.EditSavedSearchOverridesForSmokeAsync();
            modal=await WaitDialog("スマートフォルダーの手動指定");
            Click(FindButton(modal,"自動分類に戻す（手動指定を解除）"));
            confirmation=await WaitDialog("手動指定の確認");
            Click(FindButton(confirmation,"手動指定を保存"));
            await Finish(automatic);
            await Names("flat.png","pending.png");
            openManager=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitDialog("スマートフォルダー");
            Click(FindButton(manager,"手動指定を取り消す"));
            await Finish(openManager);
            await Names("flat.png","pending.png","missing.png");

            // A live manager with an unsaved rename must be closed before
            // retiring its runtime; the name must not leak into either DB.
            long beforeSwitch=(await repository.GetSavedSearchAsync(libraryId,smartId))!.Summary.Revision;
            openManager=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitDialog("スマートフォルダー");
            Named<TextBox>(manager,"変更後のスマートフォルダー名").Text="unsaved switch";
            var switching=window.OpenLibraryAsync(otherRoot);
            await Task.WhenAll(openManager,switching).WaitAsync(TimeSpan.FromSeconds(30));
            Require(!manager.IsVisible&&window.SavedSearchDialogForSmoke is null,"switch closes manager");
            Require(window.CurrentRuntime!.LibraryRoot==otherRoot&&
                window.BrowseControlsForSmoke!.State.SavedSearch is null,"foreign runtime has no scope");
            await Names("other.png");
            Require((await repository.ListSavedSearchesAsync(window.CurrentRuntime.Library.Id)).Count==0,
                "foreign library has no saved definitions");
            var foreignManager=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitDialog("スマートフォルダー");
            Require(Named<ListBox>(manager,"保存済みスマートフォルダー").Items.Count==0&&
                !manager.GetVisualDescendants().OfType<Button>().Any(b=>
                    b.Content as string is "手動指定を取り消す" or "名前・条件変更を取り消す"),
                "foreign list and receipt isolation");
            Click(FindButton(manager,"閉じる"));
            await Finish(foreignManager);

            await window.OpenLibraryAsync(libraryRoot).WaitAsync(TimeSpan.FromSeconds(30));
            Require((await repository.GetSavedSearchAsync(libraryId,smartId)) is { } current&&
                current.Summary.Revision==beforeSwitch&&current.Summary.Name=="externally renamed",
                "switch canceled unsaved rename");
            openManager=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitDialog("スマートフォルダー");
            Named<ListBox>(manager,"保存済みスマートフォルダー").SelectedIndex=0;
            Click(FindButton(manager,"選択したフォルダーを開く"));
            await Finish(openManager);
            await Names("flat.png","pending.png","missing.png");

            // Shutdown with a draft open: no implicit Save and no abandoned
            // modal owner. A fresh repository sees exactly the last commit.
            openManager=window.OpenSavedSearchManagerForSmokeAsync();
            manager=await WaitDialog("スマートフォルダー");
            Click(FindButton(manager,"保存条件を編集…"));
            var editor=await WaitDialog("保存条件を編集");
            Named<TextBox>(editor,"検索語").Text="unsaved close";
            window.Close();
            await Task.WhenAll(openManager,closed.Task).WaitAsync(TimeSpan.FromSeconds(30));
            Require(!editor.IsVisible&&window.SavedSearchDialogForSmoke is null,"close drains editor");
            var final=(await repository.GetSavedSearchAsync(libraryId,smartId))!;
            Require(final.Summary.Revision==beforeSwitch&&string.IsNullOrEmpty(final.Query.SearchText),"close canceled draft");
            foreach(var item in files)
                Require(File.ReadAllBytes(Path.Combine(libraryRoot,item.Key)).SequenceEqual(item.Value),"restart source unchanged");
            Console.WriteLine("[smart-835-lifecycle] fresh window, lazy sidebar, persisted typed query and inclusion, cancel/automatic/Undo, runtime switch, foreign isolation and close with draft passed");
        }
        finally
        {
            if(window.IsVisible)window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }
}
