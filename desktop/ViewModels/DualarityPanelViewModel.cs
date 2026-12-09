using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HIDE.Services;
using HIDE.Dualarity;
using HIDE.Dualarity.Diff;
using HIDE.Dualarity.Model;
using HIDE.Dualarity.Web;

namespace HIDE.ViewModels
{
    /// <summary>Which configurable threshold band a score falls into.</summary>
    public enum ScoreBand
    {
        Low,
        Medium,
        High
    }

    /// <summary>One row of the results grid, wrapped for display.</summary>
    public sealed partial class DualarityRowViewModel : ObservableObject
    {
        private readonly DualarityPanelViewModel _owner;

        public DualarityRowViewModel(DualarityPanelViewModel owner, DualarityResult result, int index)
        {
            _owner = owner;
            Result = result;
            Index = index;
        }

        /// <summary>
        /// The band this row's score falls into, evaluated against the panel's live thresholds.
        /// Computed here rather than in the value converter so the converter stays a pure
        /// band-to-brush map and does not have to go hunting up the visual tree for the ViewModel.
        /// </summary>
        public ScoreBand Band
        {
            get
            {
                if (ScorePercent > _owner.HighThreshold || HasWebHits) return ScoreBand.High;
                if (ScorePercent >= _owner.LowThreshold) return ScoreBand.Medium;
                return ScoreBand.Low;
            }
        }

        public DualarityResult Result { get; }

        public int Index { get; }

        public string SentenceText => Result.QuerySegment.Text;

        public double ScorePercent => HasWebHits ? 100.0 : Math.Round(Result.ScorePercent, 1);

        public string SourceName =>
            HasWebHits ? "Web Match" : (Result.SourcePath == null ? "—" : Path.GetFileName(Result.SourcePath));

        public string LocationText => HasWebHits ? "Online" : (Result.Location?.ToString() ?? "—");

        public string MatchedText => HasWebHits && WebMatches.Count > 0 
            ? WebMatches[0].Snippet 
            : (Result.BestMatch?.ReferenceSegment.Text ?? string.Empty);

        public string StrategyName => Result.BestMatch?.StrategyName ?? string.Empty;

        public int WebHitCount => _webMatches?.Count ?? Result.WebMatches.Count;

        public bool HasMatch => Result.BestMatch != null;

        public bool HasWebHits => WebHitCount > 0;

        /// <summary>Web matches from the web pass, stored separately because the Result record is immutable.</summary>
        private IReadOnlyList<WebSearchResult>? _webMatches;

        /// <summary>
        /// Merges web results into this row after the web pass completes. The Result record is
        /// immutable so web matches are held alongside it rather than in it.
        /// </summary>
        public void SetWebMatches(IReadOnlyList<WebSearchResult> matches)
        {
            _webMatches = matches;
            OnPropertyChanged(nameof(WebHitCount));
            OnPropertyChanged(nameof(HasWebHits));
        }

        public IReadOnlyList<WebSearchResult> WebMatches =>
            _webMatches ?? Result.WebMatches;

        /// <summary>
        /// Re-raises the score so the grid's threshold colouring re-evaluates after the user moves
        /// a threshold. The score itself has not changed - only the band it falls into.
        /// </summary>
        public void OnScoreThresholdsChanged() => OnPropertyChanged(nameof(Band));
    }

    /// <summary>
    /// One document the main document is checked against. Carries the full path (what the analyzer
    /// needs) and the file name (what the list shows), so the UI never has to re-derive either.
    /// </summary>
    public sealed class ReferenceDocument
    {
        public ReferenceDocument(string path) => Path = path;

        public string Path { get; }

        public string Name => System.IO.Path.GetFileName(Path);
    }

    /// <summary>
    /// Backs the Dualarity Check tool window.
    /// <para>
    /// A defensive tool: it compares a document you are writing against reference material you
    /// supply, so you can find passages that need quoting or rewording before submission. It is
    /// not a detector-evasion tool and produces no rewriting suggestions.
    /// </para>
    /// <para>
    /// All analysis is off the UI thread with <see cref="IProgress{T}"/> reporting and a live
    /// <see cref="CancellationToken"/>, because a 50-document corpus takes long enough that a
    /// blocking implementation would look like a hang.
    /// </para>
    /// </summary>
    public sealed partial class DualarityPanelViewModel : ObservableObject
    {
        private readonly Action<string, DocumentLocation> _openAtLocation;
        private CancellationTokenSource? _cts;

        public IRelayCommand<ReferenceDocument> RemoveReferenceCommand { get; }
        public IRelayCommand ClearReferencesCommand { get; }
        public IRelayCommand<DualarityRowViewModel> OpenMatchCommand { get; }
        public IRelayCommand RunAnalysisCommand { get; }
        public IRelayCommand CancelCommand { get; }
        public IRelayCommand ExportReportCommand { get; }

        public DualarityPanelViewModel(Action<string, DocumentLocation> openAtLocation)
        {
            _openAtLocation = openAtLocation ?? throw new ArgumentNullException(nameof(openAtLocation));
            RemoveReferenceCommand = new RelayCommand<ReferenceDocument>(RemoveReference);
            ClearReferencesCommand = new RelayCommand(ClearReferences);
            OpenMatchCommand = new RelayCommand<DualarityRowViewModel>(OpenMatch);
            RunAnalysisCommand = new AsyncRelayCommand(RunAnalysisAsync, () => CanRun);
            CancelCommand = new RelayCommand(Cancel, () => CanCancel);
            ExportReportCommand = new RelayCommand(ExportReport, () => HasResults);
        }



        /// <summary>
        /// The documents the main document is compared against.
        /// <para>
        /// This list, and the UI over it, did not exist until 2026-09-14: the analyze call passed a
        /// hardcoded empty array, so local comparison — the entire point of the module — could never
        /// run, and only the optional web pass did anything.
        /// </para>
        /// </summary>
        public ObservableCollection<ReferenceDocument> ReferenceDocuments { get; } =
            new ObservableCollection<ReferenceDocument>();

        public ObservableCollection<DualarityRowViewModel> Results { get; } =
            new ObservableCollection<DualarityRowViewModel>();

        /// <summary>Diff runs for the selected row, driving the side-by-side detail pane.</summary>
        public ObservableCollection<DiffRun> DiffRuns { get; } = new ObservableCollection<DiffRun>();

        private string? _mainDocumentPath;
        public string? MainDocumentPath
        {
            get => _mainDocumentPath;
            set
            {
                if (SetProperty(ref _mainDocumentPath, value))
                {
                    OnMainDocumentPathChanged(value);
                }
            }
        }

        private DualarityRowViewModel? _selectedRow;
        public DualarityRowViewModel? SelectedRow
        {
            get => _selectedRow;
            set
            {
                if (SetProperty(ref _selectedRow, value))
                {
                    OnSelectedRowChanged(value);
                }
            }
        }

        private ReferenceDocument? _selectedReference;
        public ReferenceDocument? SelectedReference
        {
            get => _selectedReference;
            set => SetProperty(ref _selectedReference, value);
        }

        private bool _isRunning;
        public bool IsRunning
        {
            get => _isRunning;
            set
            {
                if (SetProperty(ref _isRunning, value))
                {
                    OnPropertyChanged(nameof(CanRun));
                    OnPropertyChanged(nameof(CanCancel));
                    RunAnalysisCommand?.NotifyCanExecuteChanged();
                    CancelCommand?.NotifyCanExecuteChanged();
                }
            }
        }

        private string _statusText = "Choose a main document. Reference documents are optional.";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        private double _progressFraction;
        public double ProgressFraction
        {
            get => _progressFraction;
            set => SetProperty(ref _progressFraction, value);
        }

        private string? _warningText;
        public string? WarningText
        {
            get => _warningText;
            set => SetProperty(ref _warningText, value);
        }

        private double _lowThreshold = 20;
        public double LowThreshold
        {
            get => _lowThreshold;
            set
            {
                if (SetProperty(ref _lowThreshold, value))
                {
                    OnLowThresholdChanged(value);
                }
            }
        }

        private double _highThreshold = 50;
        public double HighThreshold
        {
            get => _highThreshold;
            set
            {
                if (SetProperty(ref _highThreshold, value))
                {
                    OnHighThresholdChanged(value);
                }
            }
        }

        private int _shingleWidth = 5;
        public int ShingleWidth
        {
            get => _shingleWidth;
            set => SetProperty(ref _shingleWidth, value);
        }

        private bool _paragraphGranularity;
        public bool ParagraphGranularity
        {
            get => _paragraphGranularity;
            set => SetProperty(ref _paragraphGranularity, value);
        }

        private bool _enableWebSearch = true;
        public bool EnableWebSearch
        {
            get => _enableWebSearch;
            set
            {
                if (SetProperty(ref _enableWebSearch, value))
                {
                    OnEnableWebSearchChanged(value);
                }
            }
        }

        private string _webProviderName = "DuckDuckGo";
        public string WebProviderName
        {
            get => _webProviderName;
            set
            {
                if (SetProperty(ref _webProviderName, value))
                {
                    OnWebProviderNameChanged(value);
                }
            }
        }

        private string? _googleApiKey;
        public string? GoogleApiKey
        {
            get => _googleApiKey;
            set
            {
                if (SetProperty(ref _googleApiKey, value))
                {
                    OnGoogleApiKeyChanged(value);
                }
            }
        }

        private string? _googleCx;
        public string? GoogleCx
        {
            get => _googleCx;
            set
            {
                if (SetProperty(ref _googleCx, value))
                {
                    OnGoogleCxChanged(value);
                }
            }
        }

        private string? _webQuotaText;
        public string? WebQuotaText
        {
            get => _webQuotaText;
            set => SetProperty(ref _webQuotaText, value);
        }

        private string? _webCaveatText;
        public string? WebCaveatText
        {
            get => _webCaveatText;
            set => SetProperty(ref _webCaveatText, value);
        }

        public bool IsGoogleSelected => string.Equals(WebProviderName, "Google", StringComparison.OrdinalIgnoreCase);

        public string MainDocumentName =>
            string.IsNullOrEmpty(MainDocumentPath) ? "(none selected)" : Path.GetFileName(MainDocumentPath!);

        /// <summary>Summary counts for the panel header.</summary>
        public string SummaryText
        {
            get
            {
                if (Results.Count == 0) return string.Empty;

                int high = Results.Count(r => r.ScorePercent > HighThreshold || r.HasWebHits);
                int medium = Results.Count(r => r.ScorePercent >= LowThreshold && r.ScorePercent <= HighThreshold && !r.HasWebHits);

                return Results.Count + " segments  ·  " + high + " above " +
                       HighThreshold.ToString("0") + "%  ·  " + medium + " flagged";
            }
        }

        public void LoadSettings()
        {
            try
            {
                LowThreshold = SettingsService.GetDouble(DualaritySettingsKeys.LowThreshold, 20);
                HighThreshold = SettingsService.GetDouble(DualaritySettingsKeys.HighThreshold, 50);
                ShingleWidth = SettingsService.GetInt(DualaritySettingsKeys.ShingleWidth, 5);
                EnableWebSearch = SettingsService.GetBool(DualaritySettingsKeys.WebEnabled, true);
                WebProviderName = SettingsService.GetString(DualaritySettingsKeys.WebProvider, "DuckDuckGo");
                GoogleApiKey = SettingsService.GetString(DualaritySettingsKeys.GoogleApiKey, "");
                GoogleCx = SettingsService.GetString(DualaritySettingsKeys.GoogleSearchEngineId, "");
            }
            catch
            {
                // Missing or malformed settings fall back to the defaults above rather than
                // preventing the panel from opening.
            }
            UpdateWebCaveat();
        }

        public void SaveSettings()
        {
            try
            {
                SettingsService.Set(DualaritySettingsKeys.LowThreshold, LowThreshold);
                SettingsService.Set(DualaritySettingsKeys.HighThreshold, HighThreshold);
                SettingsService.Set(DualaritySettingsKeys.ShingleWidth, ShingleWidth);
                SettingsService.Set(DualaritySettingsKeys.WebEnabled, EnableWebSearch);
                SettingsService.Set(DualaritySettingsKeys.WebProvider, WebProviderName);
                if (!string.IsNullOrEmpty(GoogleApiKey))
                    SettingsService.Set(DualaritySettingsKeys.GoogleApiKey, GoogleApiKey!);
                if (!string.IsNullOrEmpty(GoogleCx))
                    SettingsService.Set(DualaritySettingsKeys.GoogleSearchEngineId, GoogleCx!);
            }
            catch { /* non-fatal */ }
        }



        /// <summary>
        /// Adds reference documents, skipping duplicates and the main document itself.
        /// <para>
        /// The main-document guard is not pedantry: comparing a document against itself matches
        /// every sentence at 100%, which would bury any real finding under a full-length list of
        /// perfect self-matches and read as catastrophic plagiarism. Both checks report what they
        /// skipped rather than dropping files silently, so "I added six, five appeared" is
        /// explained instead of looking like a bug.
        /// </para>
        /// </summary>
        public void AddReferences(IEnumerable<string> paths)
        {
            int duplicates = 0, self = 0, added = 0;

            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;

                if (!string.IsNullOrEmpty(MainDocumentPath) &&
                    string.Equals(Path.GetFullPath(path), Path.GetFullPath(MainDocumentPath!),
                                  StringComparison.OrdinalIgnoreCase))
                {
                    self++;
                    continue;
                }

                if (ReferenceDocuments.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    duplicates++;
                    continue;
                }

                ReferenceDocuments.Add(new ReferenceDocument(path));
                added++;
            }

            var notes = new List<string>();
            if (added > 0) notes.Add($"Added {added} reference{(added == 1 ? "" : "s")}");
            if (duplicates > 0) notes.Add($"{duplicates} already in the list");
            if (self > 0) notes.Add($"{self} skipped (same as the main document)");
            if (notes.Count > 0) StatusText = string.Join(" — ", notes) + ".";

            OnPropertyChanged(nameof(ReferenceSummary));
            OnPropertyChanged(nameof(HasReferences));
        }

        private void RemoveReference(ReferenceDocument? reference)
        {
            if (reference == null) return;
            ReferenceDocuments.Remove(reference);
            OnPropertyChanged(nameof(ReferenceSummary));
            OnPropertyChanged(nameof(HasReferences));
        }

        private void ClearReferences()
        {
            ReferenceDocuments.Clear();
            OnPropertyChanged(nameof(ReferenceSummary));
            OnPropertyChanged(nameof(HasReferences));
        }

        /// <summary>
        /// Says plainly when a run will not compare against anything local, because an empty
        /// reference list and a list that found no matches produce the same empty grid.
        /// </summary>
        /// <summary>Collapses the list box when empty, so the panel isn't led by an empty box.</summary>
        public bool HasReferences => ReferenceDocuments.Count > 0;

        public string ReferenceSummary => ReferenceDocuments.Count switch
        {
            0 => EnableWebSearch
                ? "No reference documents — web search only."
                : "No reference documents — nothing to compare against.",
            1 => "1 reference document.",
            _ => $"{ReferenceDocuments.Count} reference documents."
        };

        public bool CanRun => !IsRunning && !string.IsNullOrEmpty(MainDocumentPath);

        private async Task RunAnalysisAsync()
        {
            if (string.IsNullOrEmpty(MainDocumentPath)) return;

            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            IsRunning = true;
            WarningText = null;
            Results.Clear();
            DiffRuns.Clear();
            ProgressFraction = 0;
            CancelCommand.NotifyCanExecuteChanged();

            var progress = new Progress<AnalysisProgress>(p =>
            {
                if (!IsRunning) return;
                StatusText = p.Stage + (p.Total > 1 ? " (" + p.Completed + "/" + p.Total + ")" : "...");
                ProgressFraction = p.Fraction;
            });

            var analyzer = new DualarityAnalyzer(options: new AnalysisOptions
            {
                Granularity = ParagraphGranularity ? SegmentGranularity.Paragraph : SegmentGranularity.Sentence,
                ShingleWidth = Math.Clamp(ShingleWidth, 3, 12),
                // Report anything at or above the low threshold; the grid colours the rest.
                MinScore = Math.Max(0.05, LowThreshold / 100.0)
            });

            try
            {
                // Was a hardcoded Array.Empty<string>(), which made every local comparison a no-op.
                string[] references = ReferenceDocuments.Select(r => r.Path).ToArray();

                IReadOnlyList<DualarityResult> results = await analyzer
                    .AnalyzeAsync(MainDocumentPath!, references, progress, _cts.Token)
                    .ConfigureAwait(true);

                if (analyzer.Warnings.Count > 0)
                    WarningText = string.Join(Environment.NewLine, analyzer.Warnings);

                // --- Web pass (optional) ------------------------------------------------
                Dictionary<string, IReadOnlyList<WebSearchResult>> webLookup = new();
                if (EnableWebSearch && results.Count > 0)
                {
                    webLookup = await RunWebPassInternalAsync(analyzer, results, progress, _cts.Token)
                        .ConfigureAwait(true);
                }

                // Filter and sort results
                var finalRows = new List<(DualarityResult Result, IReadOnlyList<WebSearchResult>? WebMatches)>();
                foreach (DualarityResult result in results)
                {
                    bool hasWeb = webLookup.TryGetValue(result.QuerySegment.NormalizedText, out var webMatches) && webMatches.Count > 0;
                    if (result.BestMatch != null || hasWeb)
                    {
                        finalRows.Add((result, hasWeb ? webMatches : null));
                    }
                }

                // Order by local score then by web hit count
                finalRows.Sort((a, b) => 
                {
                    int scoreCmp = b.Result.ScorePercent.CompareTo(a.Result.ScorePercent);
                    if (scoreCmp != 0) return scoreCmp;
                    int aHits = a.WebMatches?.Count ?? 0;
                    int bHits = b.WebMatches?.Count ?? 0;
                    return bHits.CompareTo(aHits);
                });

                int index = 1;
                foreach (var row in finalRows)
                {
                    var vm = new DualarityRowViewModel(this, row.Result, index++);
                    if (row.WebMatches != null) vm.SetWebMatches(row.WebMatches);
                    Results.Add(vm);
                }

                int totalMatches = Results.Count;
                int webOnly = Results.Count(r => !r.HasMatch && r.HasWebHits);

                StatusText = totalMatches == 0
                    ? "No matches found."
                    : "Done. " + totalMatches + " matched segments" + (webOnly > 0 ? $" ({webOnly} web only)." : ".");

                ProgressFraction = 1;

                OnPropertyChanged(nameof(HasResults));
                ExportReportCommand.NotifyCanExecuteChanged();
            }
            catch (OperationCanceledException)
            {
                StatusText = "Cancelled.";
                ProgressFraction = 0;
            }
            catch (Exception ex)
            {
                StatusText = "Analysis failed: " + ex.Message;
                ProgressFraction = 0;
            }
            finally
            {
                IsRunning = false;
                CancelCommand.NotifyCanExecuteChanged();
                RunAnalysisCommand.NotifyCanExecuteChanged();
                ExportReportCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(SummaryText));
            }
        }

        private bool CanCancel => IsRunning;

        private void Cancel()
        {
            _cts?.Cancel();
            StatusText = "Cancelling...";
        }

        /// <summary>
        /// Opens the matched reference document at the matched page or paragraph.
        /// <para>
        /// This is the reason the inline viewers were built first: without them a result's source
        /// and location would be a label pointing at a file HIDE could not display.
        /// </para>
        /// </summary>
        private void OpenMatch(DualarityRowViewModel? row)
        {
            row ??= SelectedRow;
            if (row?.Result.SourcePath == null || row.Result.Location == null) return;

            _openAtLocation(row.Result.SourcePath, row.Result.Location.Value);
        }

        private void OnSelectedRowChanged(DualarityRowViewModel? value)
        {
            DiffRuns.Clear();
            if (value == null) return;

            foreach (DiffRun run in LcsDiff.Compute(value.SentenceText, value.MatchedText))
                DiffRuns.Add(run);
        }

        private void OnMainDocumentPathChanged(string? value)
        {
            OnPropertyChanged(nameof(MainDocumentName));
            OnPropertyChanged(nameof(CanRun));
            RunAnalysisCommand.NotifyCanExecuteChanged();

            // Picking a main document that is already in the reference list would silently make it
            // its own reference and score 100% throughout; drop it, and say so.
            if (string.IsNullOrEmpty(value)) return;
            ReferenceDocument[] clashes = ReferenceDocuments
                .Where(r => string.Equals(Path.GetFullPath(r.Path), Path.GetFullPath(value!),
                                          StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (ReferenceDocument clash in clashes) ReferenceDocuments.Remove(clash);
            if (clashes.Length > 0)
            {
                StatusText = $"Removed {Path.GetFileName(value)} from the reference list — it is now the main document.";
                OnPropertyChanged(nameof(ReferenceSummary));
                OnPropertyChanged(nameof(HasReferences));
            }
        }

        private void OnLowThresholdChanged(double value)
        {
            RefreshRowColors();
            SaveSettings();
        }

        private void OnHighThresholdChanged(double value)
        {
            RefreshRowColors();
            SaveSettings();
        }

        private void OnEnableWebSearchChanged(bool value)
        {
            SaveSettings();
            // The reference summary's wording depends on whether the web pass will run, so it has
            // to refresh here too — otherwise an empty list keeps claiming "web search only" after
            // web search has been switched off.
            OnPropertyChanged(nameof(ReferenceSummary));
        }

        private void OnWebProviderNameChanged(string value)
        {
            OnPropertyChanged(nameof(IsGoogleSelected));
            UpdateWebCaveat();
            SaveSettings();
        }

        private void OnGoogleApiKeyChanged(string? value) => SaveSettings();

        private void OnGoogleCxChanged(string? value) => SaveSettings();

        // --- Web pass internals ---------------------------------------------------------

        /// <summary>
        /// Runs the web pass over risk-ranked sentences from the local analysis, merging web
        /// matches back into the existing result rows. Split out of RunAnalysisAsync so the
        /// local analysis remains readable.
        /// </summary>
        private async Task<Dictionary<string, IReadOnlyList<WebSearchResult>>> RunWebPassInternalAsync(
            DualarityAnalyzer analyzer,
            IReadOnlyList<DualarityResult> localResults,
            IProgress<AnalysisProgress> progress,
            CancellationToken cancellationToken)
        {
            var webLookup = new Dictionary<string, IReadOnlyList<WebSearchResult>>();
            IWebSearchProvider? provider = null;
            WebQueryCache? cache = null;
            try
            {
                string cachePath = GetCachePath();
                cache = new WebQueryCache(cachePath);
                cache.PruneExpired();

                provider = CreateWebProvider(cache);
                if (provider == null || !provider.IsConfigured)
                {
                    WarningText = (WarningText == null ? "" : WarningText + Environment.NewLine) +
                        "Web search skipped: provider not configured.";
                    return webLookup;
                }

                var selected = analyzer.SelectForWebSearch(localResults);
                if (selected.Count == 0) return webLookup;

                var webResults = await analyzer
                    .RunWebPassAsync(selected, provider, cache, progress, cancellationToken)
                    .ConfigureAwait(true);

                foreach (DualarityResult wr in webResults)
                {
                    if (wr.WebMatches.Count > 0)
                        webLookup[wr.QuerySegment.NormalizedText] = wr.WebMatches;
                }

                UpdateWebQuotaFromCache(provider, cache);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                WarningText = (WarningText == null ? "" : WarningText + Environment.NewLine) +
                    "Web search failed: " + ex.Message;
            }
            finally
            {
                cache?.Dispose();
                (provider as IDisposable)?.Dispose();
            }
            return webLookup;
        }

        private IWebSearchProvider? CreateWebProvider(WebQueryCache cache)
        {
            if (string.Equals(WebProviderName, "Google", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(GoogleApiKey) || string.IsNullOrWhiteSpace(GoogleCx))
                    return null;
                return new GoogleProgrammableSearchProvider(GoogleApiKey, GoogleCx, cache);
            }
            return new DuckDuckGoSearchProvider();
        }

        private static string GetCachePath()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HIDE");
            return Path.Combine(dir, "dualarity-cache.json");
        }

        private void UpdateWebCaveat()
        {
            IWebSearchProvider? temp = null;
            try
            {
                temp = string.Equals(WebProviderName, "Google", StringComparison.OrdinalIgnoreCase)
                    ? new GoogleProgrammableSearchProvider(null, null)
                    : new DuckDuckGoSearchProvider();
                WebCaveatText = temp.Caveat;
            }
            finally
            {
                (temp as IDisposable)?.Dispose();
            }
        }

        private void UpdateWebQuotaFromCache(IWebSearchProvider provider, WebQueryCache cache)
        {
            if (provider is GoogleProgrammableSearchProvider google)
            {
                int? remaining = google.RemainingToday();
                WebQuotaText = remaining.HasValue
                    ? remaining.Value + " / " + google.DailyQuota + " queries remaining today"
                    : null;
            }
            else
            {
                WebQuotaText = null;
            }
        }

        // --- Report export ---------------------------------------------------------------

        public bool HasResults => Results.Count > 0;

        /// <summary>
        /// The export command is provided as a relay command; the actual exporter lives in
        /// <c>XpsReportExporter</c> and is called by the view's code-behind (because it needs
        /// <c>FlowDocument</c> which is WPF-only and the ViewModel stays WPF-agnostic enough to
        /// test under xUnit without PresentationFramework).
        /// </summary>
        private void ExportReport()
        {
            // The view's code-behind hooks this command and invokes XpsReportExporter.
            // This method is intentionally empty — the view raises a Requested event.
            ExportReportRequested?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Raised when the user clicks Export Report. Handled by the view's code-behind.</summary>
        public event EventHandler? ExportReportRequested;

        /// <summary>
        /// Re-raises the score property on every row so the grid's threshold colouring re-evaluates
        /// when the user changes a threshold, without re-running the analysis.
        /// </summary>
        private void RefreshRowColors()
        {
            foreach (DualarityRowViewModel row in Results) row.OnScoreThresholdsChanged();
            OnPropertyChanged(nameof(SummaryText));
        }
    }
}
