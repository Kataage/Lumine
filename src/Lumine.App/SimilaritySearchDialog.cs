using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Lumine.Core.Similarity;
using Lumine.Library;

namespace Lumine.App;

// Explicit modal search, no work at construction/open. This initial mounted
// UI exposes evidence, pair previews and explicit non-destructive relations.
// Operations are joined on close/runtime retirement.
internal sealed class SimilaritySearchDialog : IAsyncDisposable
{
    private sealed record Candidate(SimilarityReviewTarget Target,string Name,string Evidence)
    {
        public override string ToString()=>Name+"  |  "+Evidence;
    }
    private readonly Window _window;
    private readonly LibraryRepository _repository;
    private readonly SimilarityAnalysisCoordinator _coordinator;
    private readonly SimilarityReviewSession _session;
    private readonly SimilarityReviewSource _source;
    private readonly WindowsLibrarySyncSession _sync;
    private long _seenCatalogVersion;
    private Task _catalogObserver=Task.CompletedTask;
    private readonly string _sourceName;
    private readonly ComboBox _direction=new();
    private readonly ComboBox _relationType=new()
    {
        ItemsSource=new[]{"variation","img2img","inpaint","outpaint","upscale","crop","edit","animation","reference"}
    };
    private readonly TextBox _relationNote=LumineDesign.ConfigureTextBox(new TextBox
    {
        PlaceholderText="任意のメモ",MaxLength=4096
    });
    private readonly StackPanel _relationForm=new(){IsVisible=false,Spacing=4};
    private Button _openRelation=null!,_saveRelation=null!,_undoRelation=null!;
    private SimilarityVisualPairResult? _displayedReview;
    private readonly SimilarityRelationUndoHistory _undoHistory=SimilarityRelationUndoHistory.AppSession;
    private SimilarityRelationUndoHistory.Entry? _displayedUndo;
    private readonly TextBlock _relationStatus=Text("");
    private readonly TextBlock _undoTarget=Text("");
    private bool _writingRelation,_closeRequested;
    private readonly CancellationTokenSource _lifetime=new();
    private readonly List<Button> _commands=[];
    private readonly ListBox _list=new(){MinHeight=80,MaxHeight=240};
    private readonly TextBlock _status=Text("検索条件を指定してください。");
    private readonly TextBlock _coverage=Text("");
    private readonly TextBlock _details=Text("");
    private readonly SimilarityPairPreviewPanel _preview=new();
    private readonly TextBox _d=Radius("0～64");
    private readonly TextBox _p=Radius("0～63");
    private readonly TextBox _q=Radius("0～255");
    private readonly ComboBox _candidateLimit=new()
    {
        ItemsSource=new[]{64,128,SimilarityCandidateSearch.MaxResults},SelectedIndex=0
    };
    private Button _next=null!,_exact=null!,_visual=null!,_geometry=null!,_registration=null!,_check=null!;
    private Task _operation=Task.CompletedTask;
    private SimilarityBatchCursor? _batchCursor;
    private CancellationTokenSource? _batchCancellation;
    private readonly TextBlock _batchStatus=Text("一括解析は手動で開始します。1回最大16件。");
    private readonly ComboBox _analysisMode=new()
    {
        ItemsSource=new[]{"通常の特徴量","通常＋背景違い用の特徴量"},SelectedIndex=0
    };
    private Button _batchStop=null!,_batchContinue=null!,_continuousResume=null!;
    private bool _batchHasMore;
    private bool _closed,_running,_binding;
    private Task? _showOperation;
    private TaskCompletionSource? _disposeCompletion;

    internal SimilaritySearchDialog(Window owner,LibraryRepository repository,SimilarityReviewSource source,string displayName,
        WindowsLibrarySyncSession sync,long catalogVersion)
    {
        _repository=repository;_source=source;_sourceName=displayName;
        _sync=sync;_seenCatalogVersion=catalogVersion;
        _coordinator=new(repository);_session=new(_coordinator);_session.SetSource(source);
        _window=CreativeArchiveDialogs.CreateDialog(owner,"類似画像を探す",820,720);
        var body=new StackPanel{Spacing=8};
        body.Children.Add(Heading("検索元： "+displayName));
        body.Children.Add(Text("同じライブラリ内を検索します。未解析画像は類似・派生検索の対象外です。完全重複候補はサイズで抽出し、別途バイト照合します。"));
        AutomationProperties.SetName(_analysisMode,"特徴量の解析範囲");
        body.Children.Add(Text("解析範囲（通常が既定。背景違い候補の検索には追加の特徴量が必要です。）"));
        body.Children.Add(_analysisMode);
        body.Children.Add(ButtonFor("検索元の特徴量を取得",AnalyzeAsync));
        var batchActions=new WrapPanel();
        batchActions.Children.Add(ButtonFor("未解析画像を解析（最大16件）",()=>AnalyzeBatchAsync(false)));
        _batchContinue=ButtonFor("続きの16件を解析",()=>AnalyzeBatchAsync(true));
        batchActions.Children.Add(_batchContinue);
        batchActions.Children.Add(ButtonFor("連続解析を開始",()=>AnalyzeBatchAsync(false,continuous:true)));
        _continuousResume=ButtonFor("連続解析を再開",()=>AnalyzeBatchAsync(true,continuous:true));
        batchActions.Children.Add(_continuousResume);
        _batchStop=LumineDesign.ConfigureSecondaryButton(new Button{Content="解析を一時停止",Margin=new Thickness(2)});
        _batchStop.Click+=(_,_)=>
        {
            if(_batchCancellation is not {IsCancellationRequested:false} running)return;
            running.Cancel();
            _batchStatus.Text="停止処理中…";
            RefreshButtons();
        };
        batchActions.Children.Add(_batchStop);body.Children.Add(batchActions);body.Children.Add(_batchStatus);
        _analysisMode.SelectionChanged+=(_,_) =>
        {
            if(_closed||_running)return;
            _batchCursor=null;_batchHasMore=false;
            _batchStatus.Text="解析範囲を変更しました。開始するまで解析は行いません。";
            RefreshButtons();
        };
        body.Children.Add(Text("連続解析は1件ずつ処理し、この画面を閉じると停止します。保存済みの特徴量は再取得しません。未対応・失敗などを再確認するには最初から開始してください。"));
        body.Children.Add(Heading("検索条件"));
        body.Children.Add(Text("距離の上限（小さいほど厳しい、空欄は無効）。指定した上限のいずれか1つを満たせば候補です。距離0は画素やバイト列の一致を証明しません。推奨値は未確定です。"));
        var fields=new Grid{ColumnDefinitions=new ColumnDefinitions("*,*,*")};
        var d=Field("dHash64",_d);var p=Field("pHash63",_p);var q=Field("pHash255",_q);
        Grid.SetColumn(p,1);Grid.SetColumn(q,2);
        fields.Children.Add(d);fields.Children.Add(p);fields.Children.Add(q);body.Children.Add(fields);
        bool stacked=false;
        fields.SizeChanged+=(_,e)=>
        {
            bool narrow=e.NewSize.Width<500*Lumine.Core.LumineVisualMetrics.TextScaleFactor;
            if(narrow==stacked)return;
            stacked=narrow;
            fields.ColumnDefinitions=new ColumnDefinitions(narrow?"*":"*,*,*");
            fields.RowDefinitions=new RowDefinitions(narrow?"Auto,Auto,Auto":"Auto");
            Grid.SetColumn(p,narrow?0:1);Grid.SetRow(p,narrow?1:0);
            Grid.SetColumn(q,narrow?0:2);Grid.SetRow(q,narrow?2:0);
        };
        AutomationProperties.SetName(_candidateLimit,"類似候補の表示上限");
        var limitOptions=new WrapPanel();
        var limitLabel=Text("候補の表示上限（類似・派生・背景違いの次回検索から）");
        limitLabel.VerticalAlignment=VerticalAlignment.Center;
        limitOptions.Children.Add(limitLabel);limitOptions.Children.Add(_candidateLimit);
        body.Children.Add(limitOptions);
        var searches=new WrapPanel();
        searches.Children.Add(ButtonFor("類似画像を検索",()=>SearchAsync(0),primary:true));
        searches.Children.Add(ButtonFor("派生画像を検索",()=>SearchAsync(1)));
        var transformedSearch=ButtonFor("変形仮説を優先して検索",()=>SearchAsync(5));
        AutomationProperties.SetName(transformedSearch,"変形仮説を優先して検索");searches.Children.Add(transformedSearch);
        searches.Children.Add(ButtonFor("完全重複候補を検索",()=>SearchAsync(2)));
        searches.Children.Add(ButtonFor("背景違い候補を検索",()=>SearchAsync(4)));
        body.Children.Add(Heading("検索方法"));
        body.Children.Add(searches);
        body.Children.Add(Text("背景違い候補は通常の類似順位とは別で、完全一致を示しません。変形仮説は派生の証明ではありません。"));
        var searchHelp=new Expander
        {
            Header=Text("背景違い・変形仮説の詳しい説明"),
            IsExpanded=false,
            HorizontalAlignment=HorizontalAlignment.Stretch,
            HorizontalContentAlignment=HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(searchHelp,"背景違い・変形仮説の詳しい説明");
        var searchHelpBody=new StackPanel{Spacing=6};
        searchHelpBody.Children.Add(Text("背景違い候補は透過画像と不透明画像の間での追加候補です。通常の類似順位とは別で、完全一致を示すものではありません。"));
        searchHelpBody.Children.Add(Text("変形仮説を優先する場合も候補の条件は同じです。検索元を回転・反転・切り抜いた仮説に合う候補を先に表示します。派生の証明ではありません。"));
        searchHelp.Content=searchHelpBody;
        body.Children.Add(searchHelp);
        body.Children.Add(Heading("候補"));
        body.Children.Add(_coverage);
        _list.Classes.Add("lumine-similarity-candidates");
        _list.FontSize=LumineDesign.BodyFontSize;
        _list.ItemTemplate=new FuncDataTemplate<Candidate>((candidate,_)=>
        {
            var fullText=candidate?.ToString()??string.Empty;
            var label=new TextBlock{Text=fullText,TextWrapping=TextWrapping.Wrap,FontSize=LumineDesign.BodyFontSize};
            // Long paths/evidence remain bounded in the scrollable list;
            // full text is available to automation and on hover.
            label.MaxLines=3;
            label.TextTrimming=TextTrimming.CharacterEllipsis;
            AutomationProperties.SetName(label,fullText);
            ToolTip.SetTip(label,fullText);
            return label;
        });
        AutomationProperties.SetName(_list,"画像候補");
        _list.SelectionChanged+=(_,_)=>SelectionChanged();
        body.Children.Add(_list);
        var actions=new WrapPanel();
        _next=ButtonFor("次の候補ページ",()=>SearchAsync(3));actions.Children.Add(_next);
        _check=ButtonFor("検索結果を再確認",CheckAsync);actions.Children.Add(_check);
        _exact=ButtonFor("実バイト照合",()=>CompareAsync(0));actions.Children.Add(_exact);
        _visual=ButtonFor("画像を並べて比較",()=>CompareAsync(1));actions.Children.Add(_visual);
        _geometry=ButtonFor("回転・切り抜きを比較",()=>CompareAsync(2));actions.Children.Add(_geometry);
        _registration=ButtonFor("位置ずれを補正して比較",()=>CompareAsync(3));
        AutomationProperties.SetName(_registration,"位置ずれを補正して比較");actions.Children.Add(_registration);
        body.Children.Add(actions);body.Children.Add(_preview.Control);body.Children.Add(_details);body.Children.Add(_status);
        _openRelation=ButtonFor("比較した画像を関連付ける",OpenRelationAsync);
        body.Children.Add(_openRelation);
        _relationForm.Children.Add(Text("親 → 子の方向と種類を選んでください。画像ファイルは変更しません。"));
        AutomationProperties.SetName(_direction,"関連付けの方向");
        AutomationProperties.SetName(_relationType,"関連付けの種類");
        AutomationProperties.SetName(_relationNote,"関連付けのメモ");
        _relationForm.Children.Add(Field("方向",_direction));
        _relationForm.Children.Add(Field("種類",_relationType));
        _relationForm.Children.Add(Field("メモ",_relationNote));
        var relationActions=new WrapPanel();
        _saveRelation=ButtonFor("この内容で関連付けを保存",SaveRelationAsync);
        relationActions.Children.Add(_saveRelation);
        relationActions.Children.Add(ButtonFor("関連付けの入力を閉じる",()=>{ResetRelationForm();return Task.CompletedTask;}));
        _relationForm.Children.Add(relationActions);
        body.Children.Add(_relationForm);
        _undoRelation=LumineDesign.ConfigureSecondaryButton(new Button
        {
            Content="最後に作成した関連付けを取り消す",Margin=new Thickness(2)
        });
        _undoRelation.Click+=async (_,_) =>
        {
            // Capture the visible target before ExecuteAsync refreshes controls.
            if(_displayedUndo is { } shown)await ExecuteAsync(()=>UndoRelationAsync(shown));
        };
        body.Children.Add(_undoTarget);
        body.Children.Add(_undoRelation);
        _direction.SelectionChanged+=(_,_)=>RefreshButtons();
        _relationType.SelectionChanged+=(_,_)=>RefreshButtons();
        body.Children.Add(_relationStatus);
        var root=new Grid{RowDefinitions=new RowDefinitions("*,Auto"),Margin=new Thickness(12)};
        root.Children.Add(new ScrollViewer{Content=body});
        var close=LumineDesign.ConfigureSecondaryButton(new Button{Content="閉じる",HorizontalAlignment=HorizontalAlignment.Right});
        close.Click+=(_,_)=>RequestClose();Grid.SetRow(close,1);root.Children.Add(close);
        _window.Content=root;
        _window.Closing+=(_,e)=>{if(_writingRelation)e.Cancel=true;else MarkClosed();};
        _window.Closed+=(_,_)=>MarkClosed();
        RefreshButtons();
    }
    private static TextBlock Heading(string text)=>new(){Text=text,TextWrapping=TextWrapping.Wrap,Foreground=LumineDesign.Foreground,FontWeight=FontWeight.SemiBold,FontSize=LumineDesign.DialogTitleFontSize};
    private static TextBlock Text(string text)=>new(){Text=text,TextWrapping=TextWrapping.Wrap,Foreground=LumineDesign.Foreground,FontSize=LumineDesign.BodyFontSize};
    private static TextBox Radius(string placeholder)=>LumineDesign.ConfigureTextBox(new TextBox{PlaceholderText=placeholder,MaxLength=3});
    private static StackPanel Field(string title,Control input)
    {
        if(AutomationProperties.GetName(input) is null)AutomationProperties.SetName(input,title+"距離上限");
        var panel=new StackPanel{Spacing=3,Margin=new Thickness(2)};
        panel.Children.Add(Text(title));panel.Children.Add(input);return panel;
    }
    private Button ButtonFor(string title,Func<Task> work,bool primary=false)
    {
        var button=new Button{Content=title,Margin=new Thickness(2)};
        if(primary)LumineDesign.ConfigurePrimaryButton(button);else LumineDesign.ConfigureSecondaryButton(button);
        button.Click+=async (_,_)=>await ExecuteAsync(work);
        _commands.Add(button);return button;
    }
    internal Window WindowForSmoke => _window;

    internal Task ShowAsync(Window owner)
    {
        ObjectDisposedException.ThrowIf(_disposeCompletion is not null,this);
        if(_showOperation is not null)throw new InvalidOperationException("Dialog already shown.");
        _catalogObserver=ObserveCatalogAsync();
        _showOperation=_window.ShowDialog(owner);
        return _showOperation;
    }
    private async Task ObserveCatalogAsync()
    {
        try
        {
            while(!_closed)
            {
                await _sync.WaitForCatalogChangeAsync(_seenCatalogVersion,_lifetime.Token);
                ObserveCatalogVersion();
            }
        }
        catch(OperationCanceledException) when(_lifetime.IsCancellationRequested){}
    }
    private void ObserveCatalogVersion()
    {
        if(_closed)return;
        long version=_sync.CatalogChangeVersion;
        if(version==_seenCatalogVersion)return;
        _seenCatalogVersion=version;
        _batchCursor=null;_batchHasMore=false;_batchCancellation?.Cancel();
        _session.Invalidate();ClearRows();RefreshButtons();
        _status.Text="画像の状態が更新されたため、比較結果を破棄しました。再検索してください。検索元が更新された場合は画面を開き直してください。";
    }
    private bool AcceptCatalogRead(long startedAt)
    {
        ObserveCatalogVersion();
        return !_closed&&_seenCatalogVersion==startedAt;
    }
    private void MarkClosed()
    {
        if(_closed)return;_closed=true;_session.Close();_lifetime.Cancel();_preview.Clear();
    }
    internal void RequestClose()
    {
        if(_closed)return;
        if(_writingRelation){_closeRequested=true;return;}
        MarkClosed();_window.Close();
    }
    // UI-thread owner: all callers await the same close and cancellation barrier.
    public ValueTask DisposeAsync()
    {
        if(_disposeCompletion is not null)return new(_disposeCompletion.Task);
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _disposeCompletion=completion;
        _=DisposeCoreAsync(completion);
        return new(completion.Task);
    }
    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            try
            {
                if(_showOperation is not null)
                {
                    if(!_showOperation.IsCompleted)RequestClose();
                    await _showOperation;
                }
            }
            finally
            {
                MarkClosed();
                try{await Task.WhenAll(_operation,_catalogObserver);}
                finally
                {
                    try{await _preview.DrainAsync();}
                    finally{_lifetime.Dispose();}
                }
            }
            completion.TrySetResult();
        }
        catch(Exception ex){completion.TrySetException(ex);}
    }
    private async Task ExecuteAsync(Func<Task> work)
    {
        if(_closed||_running)return;
        _running=true;_status.Text="処理中…";RefreshButtons();
        _operation=ExecuteCoreAsync(work);
        await _operation;
    }
    private async Task ExecuteCoreAsync(Func<Task> work)
    {
        try{await _preview.DrainAsync();await work();}
        catch(OperationCanceledException) when(_lifetime.IsCancellationRequested){}
        catch(Exception ex)
        {
            System.Diagnostics.Trace.TraceError(ex.ToString());
            if(!_closed){_session.Invalidate();ClearRows();_status.Text="操作を完了できませんでした。検索条件と画像の状態を確認してください。";}
        }
        finally{_running=false;if(!_closed)RefreshButtons();}
    }
    private void RefreshButtons()
    {
        bool enabled=!_closed&&!_running;
        foreach(var b in _commands)b.IsEnabled=enabled;
        _list.IsEnabled=enabled;_d.IsEnabled=enabled;_p.IsEnabled=enabled;_q.IsEnabled=enabled;_analysisMode.IsEnabled=enabled;
        _candidateLimit.IsEnabled=enabled;
        var s=_session.State;bool target=enabled&&s.Target is not null;
        _next.IsEnabled=enabled&&s.HasNextPage;
        _check.IsEnabled=enabled&&(s.Background?.Observation is not null||(s.Near?.Observation??s.Geometry?.Observation) is not null);
        _exact.IsEnabled=target;_visual.IsEnabled=target;_geometry.IsEnabled=target;_registration.IsEnabled=target;
        _batchStop.IsEnabled=!_closed&&_batchCancellation is {IsCancellationRequested:false};
        _batchContinue.IsEnabled=enabled&&_batchHasMore&&_batchCursor is not null;
        _continuousResume.IsEnabled=_batchContinue.IsEnabled;
        _openRelation.IsEnabled=target&&_displayedReview is not null&&!_relationForm.IsVisible;
        _direction.IsEnabled=enabled;_relationType.IsEnabled=enabled;_relationNote.IsEnabled=enabled;
        _saveRelation.IsEnabled=target&&_displayedReview is not null&&_relationForm.IsVisible&&
            (_direction.SelectedIndex is 0 or 1)&&_relationType.SelectedItem is string;
        _displayedUndo=_undoHistory.Peek(_source.CatalogIdentity,_source.LibraryId);
        _undoRelation.IsEnabled=enabled&&_displayedUndo is not null;
        _undoTarget.IsVisible=_displayedUndo is not null;
        _undoTarget.Text=_displayedUndo is { } last
            ?"取り消し対象："+last.Description+"（アプリを閉じるまで）":"";
        AutomationProperties.SetName(_undoRelation,_displayedUndo is { } shown
            ?"関連付けを取り消す："+shown.Description:"関連付けを取り消す");
    }
    private static int? ReadRadius(TextBox input,int max)
    {
        if(string.IsNullOrWhiteSpace(input.Text))return null;
        if(!int.TryParse(input.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int value)||value<0||value>max)
            throw new ArgumentException("Invalid radius.");
        return value;
    }
    private void ClearRows()
    {
        ClearRelationReview();
        _preview.Clear();
        _binding=true;
        try{_list.ItemsSource=Array.Empty<Candidate>();_coverage.Text="";_details.Text="";}
        finally{_binding=false;}
    }
    private async Task AnalyzeAsync()
    {
        ObserveCatalogVersion();long startedAt=_seenCatalogVersion;
        _session.Invalidate();ClearRows();
        var result=await _coordinator.AnalyzeAsync(_source.LibraryId,_source.AssetId,token: _lifetime.Token,
            expectedCatalog:_source.CatalogIdentity,expectedRevision:_source.Revision,includeBackgroundFingerprint:_analysisMode.SelectedIndex==1);
        if(!AcceptCatalogRead(startedAt))return;
        _status.Text=result.Status switch
        {
            SimilarityAnalysisStatus.Stored=>"特徴量を取得しました。検索を実行してください。",
            SimilarityAnalysisStatus.Unsupported=>"対応する静止画像形式ではありません。",
            SimilarityAnalysisStatus.BudgetExceeded=>"画像の処理予算を超えています。",
            SimilarityAnalysisStatus.Busy=>"別の画像解析が実行中です。",
            _=>"画像の状態を確認できませんでした。"
        };
    }
    private async Task AnalyzeBatchAsync(bool continuation,bool continuous=false)
    {
        ObserveCatalogVersion();long startedAt=_seenCatalogVersion;
        bool includeBackground=_analysisMode.SelectedIndex==1;
        if(continuation&&(_batchCursor is null||_batchCursor.BackgroundFingerprint!=includeBackground))
        {
            _status.Text="前回の続きは無効になりました。最初から開始してください。";
            return;
        }
        _session.Invalidate();ClearRows();
        if(!continuation){_batchCursor=null;_batchHasMore=false;}
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _batchCancellation=cancel;
        _batchStatus.Text=continuous?"連続解析を開始しています…":"一括解析を開始しています…";
        RefreshButtons();
        // Progress posts are scoped to this request, not the next batch
        // or a closed dialog. Commits are independent of progress messages.
        var report=new Progress<SimilarityBatchProgress>(p=>
        {
            if(!_closed&&!cancel.IsCancellationRequested&&ReferenceEquals(_batchCancellation,cancel))
                _batchStatus.Text=(continuous?"連続解析中（開始からの件数）\n":"")+BatchCounts(p);
        });
        try
        {
            Action<SimilarityBatchProgress> onProgress=((IProgress<SimilarityBatchProgress>)report).Report;
            var result=continuous
                ?await SimilarityContinuousAnalysis.RunAsync(_batchCursor,()=>_sync.CatalogChangeVersion,startedAt,
                    (cursor,ct)=>_coordinator.AnalyzePendingBatchAsync(_source,cursor,limit:1,token:ct,includeBackgroundFingerprint:includeBackground),onProgress,cancel.Token)
                :await _coordinator.AnalyzePendingBatchAsync(_source,_batchCursor,progress:onProgress,token:cancel.Token,includeBackgroundFingerprint:includeBackground);
            if(_closed)return;
            if(!AcceptCatalogRead(startedAt)||result.Status==SimilarityBatchStatus.CatalogChanged)
            {
                _batchCursor=null;_batchHasMore=false;
                _batchStatus.Text="画像の状態が更新されたため停止しました。取得済み分は保存されています。検索元が更新された場合は画面を開き直してください。\n"+BatchCounts(result.Progress);
                return;
            }
            _batchCursor=result.Cursor;_batchHasMore=result.HasMore;
            string state=result.Status switch
            {
                SimilarityBatchStatus.Completed=>result.HasMore?"今回の取得完了。続きがあります。":"未解析画像の確認が一巡しました。",
                SimilarityBatchStatus.Cancelled=>"一時停止しました。取得済み分は保存されています。",
                SimilarityBatchStatus.Busy=>"別の画像解析が実行中のため停止しました。終わってから再開してください。",
                _=>"予期しないエラーで停止しました。取得済み分は保存されています。"
            };
            _batchStatus.Text=state+"\n"+BatchCounts(result.Progress)+
                "\n未対応・失敗・途中更新の画像は最初から取得すると再確認できます。";
            _status.Text="検索結果を更新するには検索を実行してください。";
        }
        finally{_batchCancellation=null;if(!_closed)RefreshButtons();}
    }

    private static string BatchCounts(SimilarityBatchProgress p)=>
        $"今回 {p.Attempted}/{p.Planned}件、保存 {p.Stored}、非対応 {p.Unsupported}、予算超過 {p.BudgetExceeded}、"+
        $"取得不能 {p.Unavailable}、更新競合 {p.Conflict}、失敗 {p.Failed}";

    private async Task SearchAsync(int mode)
    {
        ObserveCatalogVersion();long startedAt=_seenCatalogVersion;
        SimilarityQueryPolicy near=default;SimilarityGeometryQueryPolicy geometry=default;
        if(mode<2||mode is 4 or 5)
        {
            if(_candidateLimit.SelectedItem is not int limit||
                limit is not (64 or 128 or SimilarityCandidateSearch.MaxResults))
            {_status.Text="候補の表示上限を選択してください。";return;}
            try
            {
                int? d=(mode is 0 or 4)?ReadRadius(_d,64):null,p=ReadRadius(_p,63),q=ReadRadius(_q,255);
                if(d is null&&p is null&&q is null)throw new ArgumentException("At least one distance limit is required.");
                near=new(d,p,q,limit);geometry=new(p,q,limit){PreferTransformedHypotheses=mode==5};
            }
            catch(ArgumentException){_status.Text="距離上限を範囲内の整数で1つ以上指定してください。";return;}
        }
        ClearRows();
        var completion=mode switch
        {
            0=>await _session.SearchNearAsync(near,_lifetime.Token),
            1 or 5=>await _session.SearchGeometryAsync(geometry,_lifetime.Token),
            4=>await _session.SearchBackgroundAsync(near,_lifetime.Token),
            3=>await _session.SearchNextAsync(_lifetime.Token),
            _=>await _session.SearchExactAsync(token:_lifetime.Token)
        };
        if(!AcceptCatalogRead(startedAt))return;
        if(completion!=SimilarityRequestCompletion.Applied)
        {_status.Text="検索できませんでした。";return;}
        var s=_session.State;
        var rows=new List<(SimilarityReviewTarget Target,string Evidence)>();
        if(s.Near?.Results is { } n&&s.Near.Observation is { } o)
        {
            rows.AddRange(n.Candidates.Select(c=>(new SimilarityReviewTarget(c.AssetId,c.SourceRevision),
                $"d64 {c.Distances.D64} / p63 {c.Distances.P63} / p255 {c.Distances.P255}")));
            Coverage(o.Snapshot,n.MatchCount,n.SkippedCount,n.Candidates.Count,n.HasMore);
        }
        else if(s.Geometry?.Results is { } g&&s.Geometry.Observation is { } go)
        {
            rows.AddRange(g.Candidates.Select(c=>(new SimilarityReviewTarget(c.AssetId,c.SourceRevision),
                $"p63 {c.P63Distance} / p255 {c.P255Distance} / 仮説 {c.HypothesisId}（{GeometryHypothesisLabel(c.HypothesisId)}）")));
            Coverage(go.Snapshot,g.MatchCount,g.SkippedCount,g.Candidates.Count,g.HasMore);
            _coverage.Text+=s.Geometry.Policy?.PreferTransformedHypotheses==true?" 変形仮説を優先（同じ条件と画像状態なら候補総数は同じ。表示順が変わります）。":" 距離順（通常の派生候補）。";
        }
        else if(s.Background?.Results is { } bg&&s.Background.Observation is { } bo)
        {
            rows.AddRange(bg.Candidates.Select(c=>(new SimilarityReviewTarget(c.AssetId,c.SourceRevision),
                $"背景違い仮説 d64 {c.Distances.D64} / p63 {c.Distances.P63} / p255 {c.Distances.P255}")));
            var evidence=bo.Snapshot;
            _coverage.Text=$"背景違い情報 {evidence.Analyzed}/{evidence.PrimaryReady}件（通常解析済みのうち）、透過 {evidence.Transparent}件、不透明 {evidence.Analyzed-evidence.Transparent}件。追加候補 {bg.MatchCount}件 / "+
                PageCoverage(bg.SkippedCount,bg.Candidates.Count,bg.HasMore)+"。通常の類似候補とは別です。";
        }
        else if(s.ExactPage is { } page)
        {
            rows.AddRange(page.Candidates.Select(c=>(new SimilarityReviewTarget(c.AssetId,c.SourceRevision),"同一サイズ・未照合")));
            _coverage.Text=$"同一サイズ候補 {page.TotalCandidates}件 / 表示 {page.Candidates.Count}件。完全一致の証明ではありません。";
        }
        else
        {
            _status.Text=mode==3?"次の候補を確認できませんでした。画像の状態または検索結果が変わった可能性があります。最初から再検索してください。":
                mode==4?"検索元の背景違い特徴量を確認できませんでした。解析範囲を通常＋背景違い用にして取得してください。":"検索元の特徴量または現在の画像状態を確認できませんでした。";
            return;
        }
        var labels=await Task.Run(()=>_repository.GetSimilarityCandidateLabelsAsync(_source.CatalogIdentity,
            _source.LibraryId,rows.Select(x=>x.Target.AssetId).ToArray(),_lifetime.Token),_lifetime.Token);
        if(!AcceptCatalogRead(startedAt))return;
        var byId=labels.ToDictionary(x=>x.AssetId);
        if(rows.Any(x=>!byId.TryGetValue(x.Target.AssetId,out var label)||label.Revision!=x.Target.Revision))
        {_session.Invalidate();ClearRows();_status.Text="候補が更新されました。再検索してください。";return;}
        _binding=true;
        try{_list.ItemsSource=rows.Select(x=>new Candidate(x.Target,byId[x.Target.AssetId].RelativePath,x.Evidence)).ToArray();}
        finally{_binding=false;}
        _status.Text=rows.Count==0?"候補はありません。解析範囲を確認してください。":"候補を選んで照合してください。";
    }
    private static string GeometryHypothesisLabel(int id)
    {
        if(id==0)return "変形なし";
        if(id is >=1 and <=7)
        {
            int degrees=id/2*90;
            return degrees==0?"左右反転":FormattableString.Invariant($"回転{degrees}°")+(id%2==1?"・左右反転":"");
        }
        if(id is >=8 and <=16)
        {
            int offset=id-8;
            string horizontal=(offset%3) switch{0=>"左",1=>"中央",_=>"右"};
            string vertical=(offset/3) switch{0=>"上",1=>"中央",_=>"下"};
            return $"75%切り抜き {horizontal}/{vertical}";
        }
        return "不明";
    }
    private static string PageCoverage(long skipped,int shown,bool more)=>
        (shown==0?"表示 0件":$"表示 {skipped+1}～{skipped+shown}位（{shown}件）")+
        (more?"、続きがあります":"");
    private void Coverage(SimilaritySnapshotEvidence e,long matches,long skipped,int shown,bool more)
    {
        _coverage.Text=$"解析済み {e.Ready}/{e.Total}件、未解析等 {e.Total-e.Ready-e.Unsupported-e.Invalid}件、非対応 {e.Unsupported}件、無効 {e.Invalid}件。候補 {matches}件 / "+
            PageCoverage(skipped,shown,more)+"。検索時点の結果です。";
    }
    private void SelectionChanged()
    {
        if(_closed||_binding||_running)return;
        ClearRelationReview();_preview.Clear();_details.Text="";
        if(_list.SelectedItem is Candidate row&&!_session.SelectTarget(row.Target))
        {_session.Invalidate();ClearRows();_status.Text="候補を再検索してください。";}
        else if(_list.SelectedItem is not Candidate)
        {
            // No target must mean no actionable comparison. Rebuild the
            // displayed state only on a fresh search, not an old selection.
            _session.Invalidate();ClearRows();_status.Text="検索を再実行してください。";
        }
        RefreshButtons();
    }
    private async Task CheckAsync()
    {
        ObserveCatalogVersion();long startedAt=_seenCatalogVersion;
        ClearRelationReview();_preview.Clear();
        var completion=await _session.CheckObservationAsync(_lifetime.Token);
        if(!AcceptCatalogRead(startedAt))return;
        _details.Text="";
        if(completion!=SimilarityRequestCompletion.Applied||(_session.State.Background?.Observation is null&&(_session.State.Near?.Observation??_session.State.Geometry?.Observation) is null))
        {ClearRows();_status.Text="検索結果を更新してください。";}
        else _status.Text="カタログの検索情報は一致しています。各候補ファイルの現在状態は照合時に確認します。";
    }
    private async Task CompareAsync(int mode)
    {
        ObserveCatalogVersion();long startedAt=_seenCatalogVersion;
        ClearRelationReview();_preview.Clear();_details.Text="";
        var completion=mode==0?await _session.VerifyExactAsync(_lifetime.Token):
            await _session.CompareVisualAsync(mode==2,token: _lifetime.Token,includePreview:true,includeRegistration:mode==3);
        if(!AcceptCatalogRead(startedAt))return;
        if(completion!=SimilarityRequestCompletion.Applied){_status.Text="比較できませんでした。";return;}
        var s=_session.State;
        if(mode==0&&s.ExactPair is { } exact)
        {
            _details.Text=exact.Status switch
            {
                SimilarityExactPairStatus.Identical=>"比較時点で全バイト一致。SHA-256: "+exact.Evidence?.Sha256,
                SimilarityExactPairStatus.Different=>"ファイルのバイト列は異なります。",
                _=>"照合不能（"+exact.Status+"）"
            };
        }
        else if(s.Visual is {Status:SimilarityVisualPairStatus.Compared,Evidence:{ } visual})
        {
            var pair=_session.TakePreviews();
            if(pair is null)throw new InvalidOperationException("Comparison preview unavailable.");
            await _preview.ShowAsync(pair,_lifetime.Token);
            if(!AcceptCatalogRead(startedAt)){_preview.Clear();return;}
            var l=visual.Local;
            _details.Text=FormattableString.Invariant($"局所差分（0～255） 平均 {l.MeanWhiteRgb:F2} / 最大 {l.MaxWhiteRgb:F2} / 上位4平均 {l.TopFourMeanWhiteRgb:F2}\n透過 {l.MaxAlpha:F2} / 黒背景 {l.MaxBlackRgb:F2}。画素ダイジェスト一致: {visual.NormalizedRasterDigestMatches}。同一性の確定ではありません。");
            if(s.Visual.Registration is { } registration)
                _details.Text+="\n"+FormatRegistration(registration);
            if(s.Visual.Geometry is { } hypotheses)
            {
                var best=hypotheses.OrderBy(x=>x.Local.MeanWhiteRgb).ThenBy(x=>x.RelativeAspectError).First();
                _details.Text+="\n"+FormattableString.Invariant($"26仮説の最小平均差分: {best.Local.MeanWhiteRgb:F2} ({best.Kind}, {best.ClockwiseQuarterTurns*90}°, 反転 {best.MirrorAfterRotation}, 切り抜き {best.CropX},{best.CropY},{best.CropSide})。派生方向を証明するものではありません。");
            }
        }
        else _details.Text="比較不能（"+s.Visual?.Status+"）";
        if(mode!=0&&s.Visual?.Review is not null)
            _displayedReview=_session.State.Visual;
        _status.Text="比較結果（比較時点の情報）";
    }

    private static string FormatRegistration(SimilarityRegistrationReview registration)
    {
        if(registration.Status==SimilarityRegistrationStatus.DifferentCanvas)
            return "位置ずれ補正は同じ画素寸法の画像に限ります。通常比較結果を表示しています。";
        if(registration.Status==SimilarityRegistrationStatus.RasterBudgetUnavailable)
            return "位置ずれ補正は片画像800万画素までです。通常比較結果を表示しています。";
        if(registration.Evidence is not { } r)return "位置ずれ補正結果を取得できませんでした。";
        string text=FormattableString.Invariant($"位置ずれ補正：右画像を X {r.ShiftX:+0;-0;0}px / Y {r.ShiftY:+0;-0;0}px 移動（正は右・下）。重なり {r.Registered.Overlap*100:F3}%\n元画素の局所差分・上位4平均 {r.Unregistered.TopFourMeanWhiteRgb:F2} → {r.Registered.TopFourMeanWhiteRgb:F2}（0～255）\n重なり外の不透明度総量の割合：左 {r.Registered.AlphaLossLeft*100:F2}% / 右 {r.Registered.AlphaLossRight*100:F2}%（不透明度総量が0の場合も0%。重なり外は比較対象外）。");
        if(r.AtSearchBoundary)text+="\n探索範囲の端に達しました。範囲外の位置ずれは確認できません。";
        if(r.ExactObjectiveTie)text+="\n同じ評価値の候補があり、位置を一意に決められません。";
        return text+"\n±24px、重なり95%以上の平行移動のみ。表示画像は補正前です。順位・同一性・派生方向を確定するものではありません。";
    }

    private void ResetRelationForm()
    {
        _relationForm.IsVisible=false;
        _direction.SelectedIndex=-1;
        _relationType.SelectedIndex=-1;
        _relationNote.Text="";
    }

    private void ClearRelationReview()
    {
        _displayedReview=null;
        ResetRelationForm();
    }

    private Task OpenRelationAsync()
    {
        ObserveCatalogVersion();
        if(_displayedReview is null||_list.SelectedItem is not Candidate row)return Task.CompletedTask;
        ResetRelationForm();
        _direction.ItemsSource=new[]{$"{_sourceName} → {row.Name}",$"{row.Name} → {_sourceName}"};
        _direction.SelectedIndex=-1;
        _relationForm.IsVisible=true;
        _direction.Focus();
        return Task.CompletedTask;
    }

    private async Task SaveRelationAsync()
    {
        ObserveCatalogVersion();
        if(!_relationForm.IsVisible||_displayedReview is not { } reviewed||
            !ReferenceEquals(reviewed,_session.State.Visual)||_list.SelectedItem is not Candidate row||
            _session.State.Target!=row.Target||_direction.SelectedIndex is not (0 or 1)||
            _relationType.SelectedItem is not string relationType)return;
        bool reverse=_direction.SelectedIndex==1;
        string label=(reverse?$"{row.Name} → {_sourceName}":$"{_sourceName} → {row.Name}")+$"（{relationType}）";
        _writingRelation=true;
        try
        {
            var result=await _coordinator.CreateReviewedRelationAsync(reviewed,reverse,relationType,
                _relationNote.Text,_lifetime.Token);
            if(result is {Status:SimilarityRelationActionStatus.Created,Receipt:{ } receipt})
            {
                _undoHistory.Remember(receipt,label);
                ResetRelationForm();
                _relationStatus.Text="保存しました："+label+"。このライブラリで最後に作成した関連付けを、アプリを閉じるまで取り消せます。";
                _status.Text="画像ファイルは変更していません。";
            }
            else
            {
                if(result.Status is SimilarityRelationActionStatus.SourceUnavailable or SimilarityRelationActionStatus.CatalogChanged)
                {
                    _session.Invalidate();ClearRows();
                }
                _relationStatus.Text=result.Status switch
                {
                    SimilarityRelationActionStatus.AlreadyExists=>"同じ関連付けが既にあります。上書きしていません。",
                    SimilarityRelationActionStatus.Busy=>"別の画像解析が実行中です。後でもう一度お試しください。",
                    _=>"比較した画像の現在状態を確認できません。再検索・比較してください。"
                };
                _status.Text="関連付けは追加されていません。";
            }
        }
        finally
        {
            _writingRelation=false;
            if(_closeRequested)RequestClose();
        }
    }

    private async Task UndoRelationAsync(SimilarityRelationUndoHistory.Entry last)
    {
        if(!ReferenceEquals(last,_undoHistory.Peek(_source.CatalogIdentity,_source.LibraryId)))
        {
            _relationStatus.Text="取り消し対象が変わりました。表示されている対象を確認してください。";
            _status.Text="関連付けは変更していません。";
            return;
        }
        _writingRelation=true;
        try
        {
            bool removed=await _coordinator.UndoReviewedRelationAsync(last.Receipt,_lifetime.Token);
            _undoHistory.Forget(last);
            _relationStatus.Text=removed
                ?"取り消しました："+last.Description
                :"保存時の関連付けと一致しないため、現在の関連付けは変更していません。";
            _status.Text="画像ファイルは変更していません。";
        }
        finally
        {
            _writingRelation=false;
            if(_closeRequested)RequestClose();
        }
    }
}
