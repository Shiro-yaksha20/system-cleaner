using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using SystemCleaner.App.Services;

namespace SystemCleaner.App.ViewModels;

public sealed class VirusTotalViewModel : ObservableObject, IDisposable
{
    private readonly IVirusTotalService _service;
    private readonly INotificationService _notificationService;
    private readonly RelayCommand _browseFileCommand;
    private readonly RelayCommand _scanFileCommand;
    private readonly RelayCommand _scanUrlCommand;
    private readonly RelayCommand _refreshCommand;
    private readonly RelayCommand _cancelCommand;
    private readonly RelayCommand _refreshQuotaCommand;
    private readonly ObservableCollection<VirusTotalSubmissionViewModel> _history = new();
    private CancellationTokenSource? _operationCts;
    private CancellationTokenSource? _quotaRefreshCts;
    private bool _disposed;
    private string? _selectedFilePath;
    private string _urlInput = string.Empty;
    private VirusTotalSubmissionViewModel? _selectedSubmission;
    private bool _isBusy;
    private string _statusMessage = "Ready.";
    private bool _hasQuotaInfo;
    private string _quotaSummary = "Quota unavailable.";
    private string _quotaDetails = "Add your VirusTotal API key in Settings to track rate limits.";
    private DateTime _lastQuotaRefreshRequestUtc = DateTime.MinValue;
    private bool _isQuotaRefreshing;
    private const string RateLimitWaitingMessage = "VirusTotal rate limit reached. Waiting for quota...";
    private const string RateLimitRecoveredMessage = "VirusTotal quota restored. Ready.";
    private static readonly TimeSpan QuotaRefreshCooldown = TimeSpan.FromMinutes(2);

    public VirusTotalViewModel(IVirusTotalService service, INotificationService notificationService)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _service.ApiKeyChanged += OnApiKeyChanged;
        _service.QuotaUpdated += OnQuotaUpdated;
        _service.RateLimitStateChanged += OnRateLimitStateChanged;

        ResetQuotaInfo();
        ApplyQuota(_service.LatestQuota);
        if (HasApiKey)
        {
            RequestQuotaRefresh(force: true);
        }

        if (_service.IsWaitingForQuota)
        {
            UpdateRateLimitStatus(true);
        }

        _browseFileCommand = new RelayCommand(BrowseFile);
        _scanFileCommand = new RelayCommand(async () => await ScanFileAsync(), CanExecuteScanFile);
        _scanUrlCommand = new RelayCommand(async () => await ScanUrlAsync(), CanExecuteScanUrl);
        _refreshCommand = new RelayCommand(async () => await RefreshSelectedAsync(), CanExecuteRefresh);
        _cancelCommand = new RelayCommand(() => CancelCurrentOperation(), () => IsBusy);
        _refreshQuotaCommand = new RelayCommand(() => RequestQuotaRefresh(force: true), () => HasApiKey && !IsBusy && !IsQuotaRefreshing);

        if (!HasApiKey)
        {
            StatusMessage = "Add your VirusTotal API key in Settings to submit scans.";
        }
    }

    public ObservableCollection<VirusTotalSubmissionViewModel> History => _history;

    public ICommand BrowseFileCommand => _browseFileCommand;

    public ICommand ScanFileCommand => _scanFileCommand;

    public ICommand ScanUrlCommand => _scanUrlCommand;

    public ICommand RefreshCommand => _refreshCommand;

    public ICommand CancelCommand => _cancelCommand;

    public ICommand RefreshQuotaCommand => _refreshQuotaCommand;

    public string? SelectedFilePath
    {
        get => _selectedFilePath;
        set
        {
            if (SetProperty(ref _selectedFilePath, value))
            {
                _scanFileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string UrlInput
    {
        get => _urlInput;
        set
        {
            if (SetProperty(ref _urlInput, value))
            {
                _scanUrlCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public VirusTotalSubmissionViewModel? SelectedSubmission
    {
        get => _selectedSubmission;
        set
        {
            if (SetProperty(ref _selectedSubmission, value))
            {
                _refreshCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool HasQuotaInfo
    {
        get => _hasQuotaInfo;
        private set => SetProperty(ref _hasQuotaInfo, value);
    }

    public string QuotaSummary
    {
        get => _quotaSummary;
        private set => SetProperty(ref _quotaSummary, value);
    }

    public string QuotaDetails
    {
        get => _quotaDetails;
        private set => SetProperty(ref _quotaDetails, value);
    }

    public bool IsQuotaRefreshing
    {
        get => _isQuotaRefreshing;
        private set
        {
            if (SetProperty(ref _isQuotaRefreshing, value))
            {
                _refreshQuotaCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasApiKey => _service.HasApiKey;

    public void EnsureQuotaRefreshOnNavigate()
    {
        if (!HasApiKey)
        {
            return;
        }

        RequestQuotaRefresh();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _service.ApiKeyChanged -= OnApiKeyChanged;
        _service.QuotaUpdated -= OnQuotaUpdated;
        _service.RateLimitStateChanged -= OnRateLimitStateChanged;
        CancelCurrentOperation();
        CancelQuotaRefresh();
    }

    private bool CanExecuteScanFile()
    {
        return HasApiKey && !IsBusy && !string.IsNullOrWhiteSpace(SelectedFilePath) && File.Exists(SelectedFilePath);
    }

    private bool CanExecuteScanUrl()
    {
        return HasApiKey && !IsBusy && !string.IsNullOrWhiteSpace(UrlInput);
    }

    private bool CanExecuteRefresh()
    {
        return HasApiKey && !IsBusy && SelectedSubmission is not null;
    }

    private void BrowseFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select a file to analyze",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() == true)
        {
            SelectedFilePath = dialog.FileName;
            StatusMessage = $"Ready to scan {Path.GetFileName(dialog.FileName)}.";
        }
    }

    private async Task ScanFileAsync()
    {
        if (!CanExecuteScanFile())
        {
            if (!HasApiKey)
            {
                StatusMessage = "Enter your VirusTotal API key in Settings.";
            }
            return;
        }

        var path = SelectedFilePath!;
        SelectedSubmission = null;
        await RunOperationAsync(async token =>
        {
            StatusMessage = "Uploading file to VirusTotal...";
            var analysis = await _service.AnalyzeFileAsync(path, token);
            HandleAnalysisResult(analysis, Path.GetFileName(path));
        }, ex => HandleSubmissionException(ex, Path.GetFileName(path), "File"));
    }

    private async Task ScanUrlAsync()
    {
        if (!CanExecuteScanUrl())
        {
            if (!HasApiKey)
            {
                StatusMessage = "Enter your VirusTotal API key in Settings.";
            }
            return;
        }

        var trimmed = UrlInput.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = $"https://{trimmed}";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
        {
            StatusMessage = "This is not a web address.";
            return;
        }

        SelectedSubmission = null;
        await RunOperationAsync(async token =>
        {
            StatusMessage = "Submitting URL to VirusTotal...";
            var analysis = await _service.AnalyzeUrlAsync(trimmed, token);
            HandleAnalysisResult(analysis, trimmed);
        }, ex => HandleSubmissionException(ex, trimmed, "URL"));
    }

    private async Task RefreshSelectedAsync()
    {
        if (!CanExecuteRefresh())
        {
            return;
        }

        var selected = SelectedSubmission;
        if (selected is null)
        {
            return;
        }

        await RunOperationAsync(async token =>
        {
            StatusMessage = "Refreshing analysis...";
            var analysis = await _service.RefreshAnalysisAsync(selected.AnalysisId, token);
            HandleAnalysisResult(analysis, selected.DisplayName);
        }, ex => HandleSubmissionException(ex, selected.DisplayName, selected.SubmissionType));
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> operation, Func<VirusTotalException, bool>? handleVirusTotalException = null)
    {
        if (IsBusy)
        {
            return;
        }

        CancelCurrentOperation();
        _operationCts = new CancellationTokenSource();
        IsBusy = true;

        try
        {
            await operation(_operationCts.Token);
            if (!IsBusy)
            {
                return;
            }
            StatusMessage = string.IsNullOrWhiteSpace(StatusMessage) ? "Completed." : StatusMessage;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Operation canceled.";
        }
        catch (VirusTotalException ex)
        {
            var handled = handleVirusTotalException is not null && handleVirusTotalException(ex);
            if (!handled)
            {
                StatusMessage = ex.Message;
                DiagnosticLogger.Log(ex, nameof(VirusTotalViewModel));
                PublishNotification(NotificationSeverity.Error, "VirusTotal request failed.", ex.Message);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = "VirusTotal request failed.";
            DiagnosticLogger.Log(ex, nameof(VirusTotalViewModel));
            PublishNotification(NotificationSeverity.Error, "VirusTotal request failed.", ex.Message);
        }
        finally
        {
            CancelCurrentOperation(false);
            IsBusy = false;
        }
    }

    private void HandleAnalysisResult(VirusTotalAnalysis? analysis, string resourceName)
    {
        if (analysis is null)
        {
            StatusMessage = "VirusTotal did not return analysis data.";
            return;
        }

        var existing = _history.FirstOrDefault(item => item.AnalysisId == analysis.Id);
        if (existing is null)
        {
            existing = new VirusTotalSubmissionViewModel(analysis.Id);
            _history.Insert(0, existing);
        }

        existing.Update(analysis, resourceName);
        SelectedSubmission = existing;

        var status = analysis.Status?.Trim().ToLowerInvariant() ?? string.Empty;
        if (status is "queued" or "in-progress" or "running")
        {
            const string pendingMessage = "VirusTotal is still processing this submission. Select it later and click Refresh.";
            existing.SetPendingMessage(pendingMessage);
            StatusMessage = pendingMessage;
            return;
        }

        if (status is "error" or "failed")
        {
            const string failureMessage = "VirusTotal reported a problem with this submission. Try refreshing in a moment.";
            existing.SetPendingMessage(failureMessage);
            StatusMessage = failureMessage;
            return;
        }

        StatusMessage = existing.HasDetections
            ? existing.DetectionHeadline
            : $"Analysis complete. {existing.DetectionHeadline}";

        RequestQuotaRefresh(force: true);
    }

    private void OnQuotaUpdated(object? sender, VirusTotalQuotaInfo quota)
    {
        RunOnUiThread(() =>
        {
            ApplyQuota(quota);
            IsQuotaRefreshing = false;
        });
    }

    private void OnRateLimitStateChanged(object? sender, bool isWaiting)
    {
        RunOnUiThread(() => UpdateRateLimitStatus(isWaiting));
    }

    private void UpdateRateLimitStatus(bool isWaiting)
    {
        if (isWaiting)
        {
            StatusMessage = RateLimitWaitingMessage;
            return;
        }

        if (string.Equals(StatusMessage, RateLimitWaitingMessage, StringComparison.Ordinal))
        {
            StatusMessage = RateLimitRecoveredMessage;
        }
    }

    private void ResetQuotaInfo()
    {
        HasQuotaInfo = true;

        if (!HasApiKey)
        {
            QuotaSummary = "Add your API key to see VirusTotal quota.";
            QuotaDetails = "Open Settings, paste your VirusTotal API key, and run a scan to retrieve current usage.";
            return;
        }

        QuotaSummary = "Hover to see VirusTotal quota usage.";
        QuotaDetails = "Run a scan to populate your remaining per-minute and per-day limits.";
    }

    private void ApplyQuota(VirusTotalQuotaInfo quota)
    {
        if (!HasApiKey)
        {
            QuotaSummary = "Add your API key to see VirusTotal quota.";
            QuotaDetails = "Open Settings, paste your VirusTotal API key, and run a scan to retrieve current usage.";
            return;
        }

        if (quota is null || !quota.HasData)
        {
            QuotaSummary = "Quota data pending...";
            QuotaDetails = "VirusTotal will provide rate-limit headers after the next successful response.";
            return;
        }

        QuotaSummary = BuildQuotaSummary(quota);
        QuotaDetails = BuildQuotaDetails(quota);
    }

    private void RequestQuotaRefresh(bool force = false)
    {
        if (!HasApiKey)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (!force)
        {
            if (IsQuotaRefreshing)
            {
                return;
            }

            if (now - _lastQuotaRefreshRequestUtc < QuotaRefreshCooldown)
            {
                return;
            }
        }

        _lastQuotaRefreshRequestUtc = now;

        CancelQuotaRefresh();
        IsQuotaRefreshing = true;
        HasQuotaInfo = true;
        QuotaSummary = "Fetching quota...";
        QuotaDetails = "Contacting VirusTotal for updated rate limits.";

        _quotaRefreshCts = new CancellationTokenSource();
        var token = _quotaRefreshCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshQuotaWithRetryAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Ignore cancellation.
            }
            finally
            {
                RunOnUiThread(() => IsQuotaRefreshing = false);
            }
        }, token);
    }

    private void CancelQuotaRefresh()
    {
        if (_quotaRefreshCts is null)
        {
            return;
        }

        if (!_quotaRefreshCts.IsCancellationRequested)
        {
            _quotaRefreshCts.Cancel();
        }

        _quotaRefreshCts.Dispose();
        _quotaRefreshCts = null;
        IsQuotaRefreshing = false;
    }

    private async Task RefreshQuotaWithRetryAsync(CancellationToken token)
    {
        Exception? lastError = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await _service.RefreshQuotaAsync(token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                DiagnosticLogger.Log(ex, nameof(VirusTotalViewModel));
                if (attempt == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
                }
            }
        }

        if (lastError is not null)
        {
            UpdateQuotaStatus("Quota refresh failed.", "VirusTotal did not return quota headers. Try again after your next scan.");
        }
    }

    private void UpdateQuotaStatus(string summary, string details)
    {
        RunOnUiThread(() =>
        {
            QuotaSummary = summary;
            QuotaDetails = details;
        });
    }

    private static void RunOnUiThread(Action action)
    {
        if (Application.Current is { Dispatcher: { } dispatcher })
        {
            if (dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }
        }
        else
        {
            action();
        }
    }

    private static string BuildQuotaSummary(VirusTotalQuotaInfo quota)
    {
        var parts = new List<string>();

        var userBucket = SelectPreferredBucket(quota.User);
        if (userBucket is not null)
        {
            parts.Add($"User {FormatSummaryBucket(userBucket)}");
        }

        var appBucket = SelectPreferredBucket(quota.App);
        if (appBucket is not null)
        {
            parts.Add($"App {FormatSummaryBucket(appBucket)}");
        }

        return parts.Count > 0 ? string.Join(" | ", parts) : "Quota data pending...";
    }

    private static string BuildQuotaDetails(VirusTotalQuotaInfo quota)
    {
        var builder = new StringBuilder();
        AppendQuotaSection(builder, "User limits", quota.User);
        if (quota.User.Count > 0 && quota.App.Count > 0)
        {
            builder.AppendLine();
        }

        AppendQuotaSection(builder, "Application limits", quota.App);

        var result = builder.ToString().Trim();
        return result.Length == 0
            ? "VirusTotal returned rate-limit headers but no structured data was parsed."
            : result;
    }

    private static void AppendQuotaSection(StringBuilder builder, string title, IReadOnlyList<VirusTotalQuotaBucket> buckets)
    {
        if (buckets.Count == 0)
        {
            return;
        }

        builder.AppendLine(title + ":");
        foreach (var bucket in SortBuckets(buckets))
        {
            builder.Append("- ");
            builder.AppendLine(FormatDetailBucket(bucket));
        }
    }

    private static IEnumerable<VirusTotalQuotaBucket> SortBuckets(IReadOnlyList<VirusTotalQuotaBucket> buckets)
    {
        return buckets
            .OrderBy(bucket => GetWindowOrder(bucket.Window))
            .ThenBy(bucket => bucket.Window, StringComparer.OrdinalIgnoreCase);
    }

    private static VirusTotalQuotaBucket? SelectPreferredBucket(IReadOnlyList<VirusTotalQuotaBucket> buckets)
    {
        if (buckets.Count == 0)
        {
            return null;
        }

        foreach (var window in new[] { "minute", "hour", "day" })
        {
            var match = buckets.FirstOrDefault(bucket => string.Equals(bucket.Window, window, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return buckets[0];
    }

    private static string FormatSummaryBucket(VirusTotalQuotaBucket bucket)
    {
        var window = NormalizeWindowLabel(bucket.Window);
        var remaining = FormatQuotaValue(bucket.Remaining);
        var limit = FormatQuotaValue(bucket.Limit);
        return $"{remaining}/{limit} {window}";
    }

    private static string FormatDetailBucket(VirusTotalQuotaBucket bucket)
    {
        var window = NormalizeWindowLabel(bucket.Window);
        var remaining = FormatQuotaValue(bucket.Remaining);
        var limit = FormatQuotaValue(bucket.Limit);
        return $"{window}: {remaining} remaining of {limit}";
    }

    private static string NormalizeWindowLabel(string? window)
    {
        return string.IsNullOrWhiteSpace(window) ? "unknown" : window;
    }

    private static string FormatQuotaValue(int value)
    {
        if (value < 0)
        {
            return "?";
        }

        return value.ToString("N0", CultureInfo.CurrentCulture);
    }

    private static int GetWindowOrder(string? window)
    {
        return window?.ToLowerInvariant() switch
        {
            "minute" => 0,
            "hour" => 1,
            "day" => 2,
            "month" => 3,
            _ => 4
        };
    }

    private bool HandleSubmissionException(VirusTotalException exception, string resourceName, string submissionType)
    {
        var handled = false;

        if (TryExtractAnalysisId(exception.Message, out var analysisId))
        {
            var message = "VirusTotal is still processing this submission. Select it later and choose Refresh.";
            var entry = _history.FirstOrDefault(item => item.AnalysisId == analysisId);
            if (entry is null)
            {
                entry = new VirusTotalSubmissionViewModel(analysisId);
                _history.Insert(0, entry);
            }

            entry.MarkPending(message, submissionType, resourceName);
            SelectedSubmission = entry;
            StatusMessage = message;
            PublishNotification(NotificationSeverity.Info, message);
            handled = true;
            DiagnosticLogger.Log(exception, nameof(VirusTotalViewModel));
        }
        else if (exception.StatusCode == HttpStatusCode.TooManyRequests)
        {
            StatusMessage = "VirusTotal rate limit reached. Wait a moment and try again.";
            PublishNotification(NotificationSeverity.Warning, "VirusTotal rate limit reached.");
            handled = true;
            DiagnosticLogger.Log(exception, nameof(VirusTotalViewModel));
        }
        else if (exception.StatusCode == HttpStatusCode.Unauthorized)
        {
            StatusMessage = "VirusTotal rejected the API key. Double-check the key in Settings.";
            PublishNotification(NotificationSeverity.Error, "VirusTotal rejected the API key.");
            handled = true;
            DiagnosticLogger.Log(exception, nameof(VirusTotalViewModel));
        }
        else if (exception.StatusCode == HttpStatusCode.Forbidden)
        {
            StatusMessage = "VirusTotal denied the request (HTTP 403). The key might lack file upload permissions or the quota is exhausted.";
            PublishNotification(NotificationSeverity.Warning, "VirusTotal denied the request.");
            handled = true;
            DiagnosticLogger.Log(exception, nameof(VirusTotalViewModel));
        }
        else if (exception.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            StatusMessage = "This file is too large. VirusTotal takes files up to 650 MB.";
            PublishNotification(NotificationSeverity.Warning, "File exceeds VirusTotal size limits.");
            handled = true;
            DiagnosticLogger.Log(exception, nameof(VirusTotalViewModel));
        }
        else if (exception.StatusCode == HttpStatusCode.RequestTimeout)
        {
            StatusMessage = "VirusTotal timed out while processing. Select the submission and click Refresh in a bit.";
            PublishNotification(NotificationSeverity.Warning, "VirusTotal request timed out.");
            handled = true;
            DiagnosticLogger.Log(exception, nameof(VirusTotalViewModel));
        }

        return handled;
    }

    private static bool TryExtractAnalysisId(string? message, out string analysisId)
    {
        analysisId = string.Empty;
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        const string marker = " for ";
        var index = message.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return false;
        }

        var extracted = message[(index + marker.Length)..].Trim();
        // An id never holds spaces. Without this, "not authorized for this operation" reads as a pending scan.
        if (string.IsNullOrWhiteSpace(extracted) || extracted.Contains(' '))
        {
            return false;
        }

        analysisId = extracted;
        return true;
    }

    private void PublishNotification(NotificationSeverity severity, string message, string? detail = null)
    {
        _notificationService.Publish(message, severity, detail, nameof(VirusTotalViewModel));
    }

    private void CancelCurrentOperation(bool requestCancellation = true)
    {
        if (_operationCts is null)
        {
            return;
        }

        if (requestCancellation && !_operationCts.IsCancellationRequested)
        {
            _operationCts.Cancel();
        }

        _operationCts.Dispose();
        _operationCts = null;
    }

    private void RaiseCommandStates()
    {
        _scanFileCommand.RaiseCanExecuteChanged();
        _scanUrlCommand.RaiseCanExecuteChanged();
        _refreshCommand.RaiseCanExecuteChanged();
        _cancelCommand.RaiseCanExecuteChanged();
        _refreshQuotaCommand.RaiseCanExecuteChanged();
    }

    private void OnApiKeyChanged(object? sender, EventArgs e)
    {
        RaisePropertyChanged(nameof(HasApiKey));
        RaiseCommandStates();
        StatusMessage = HasApiKey ? "Ready." : "Add your VirusTotal API key in Settings to submit scans.";

        ResetQuotaInfo();
        if (HasApiKey)
        {
            ApplyQuota(_service.LatestQuota);
            RequestQuotaRefresh(force: true);
        }
    }
}
