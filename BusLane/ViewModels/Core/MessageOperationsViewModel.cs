namespace BusLane.ViewModels.Core;

using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using BusLane.Models;
using BusLane.Models.Logging;
using BusLane.Services.Abstractions;
using BusLane.Services.Infrastructure;
using BusLane.Services.ServiceBus;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

/// <summary>
/// Handles all message-related operations: loading, filtering, selection, bulk operations.
/// </summary>
public partial class MessageOperationsViewModel : ViewModelBase
{
    private readonly Func<IServiceBusOperations?> _getOperations;
    private readonly IPreferencesService _preferencesService;
    private readonly ILogSink _logSink;
    private readonly Func<string?> _getEntityName;
    private readonly Func<string?> _getSubscriptionName;
    private readonly Func<bool> _getRequiresSession;
    private readonly Func<bool> _getShowDeadLetter;
    private readonly Func<long> _getKnownMessageCount;
    private readonly Action<string> _setStatus;
    private readonly ICorrelationMessageCatalog? _correlationCatalog;
    private readonly Func<CorrelationSourceContext?>? _getCorrelationContext;

    private string GetEntityDisplayName()
    {
        var entityName = _getEntityName() ?? "Unknown";
        var subscription = _getSubscriptionName();
        var dlq = _getShowDeadLetter() ? " (DLQ)" : "";
        return subscription != null ? $"{entityName}/{subscription}{dlq}" : $"{entityName}{dlq}";
    }

    [ObservableProperty] private bool _isLoadingMessages;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedMessageBody))]
    [NotifyPropertyChangedFor(nameof(IsMessageBodyJson))]
    [NotifyPropertyChangedFor(nameof(IsMessageBodyXml))]
    [NotifyPropertyChangedFor(nameof(FormattedApplicationProperties))]
    [NotifyCanExecuteChangedFor(nameof(ExpandMessageDetailsCommand))]
    private MessageInfo? _selectedMessage;

    [ObservableProperty] private bool _isMessageDetailExpanded;

    partial void OnSelectedMessageChanged(MessageInfo? value)
    {
        IsMessageDetailExpanded = false;
    }

    private bool CanExpandMessageDetails(MessageInfo? message) => message != null || SelectedMessage != null;

    [RelayCommand(CanExecute = nameof(CanExpandMessageDetails))]
    private void ExpandMessageDetails(MessageInfo? message)
    {
        if (message != null)
            SelectedMessage = message;
        IsMessageDetailExpanded = true;
    }

    [RelayCommand]
    private void CollapseMessageDetails() => IsMessageDetailExpanded = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedMessages))]
    [NotifyPropertyChangedFor(nameof(SelectedMessagesCount))]
    [NotifyPropertyChangedFor(nameof(CanResubmitDeadLetters))]
    private bool _isMultiSelectMode;

    [ObservableProperty] private int _selectionVersion;
    [ObservableProperty]
    private bool _sortDescending = true;

    [ObservableProperty] private string _messageSearchText = "";
    [ObservableProperty] private string _deferredSequenceNumbersText = "";
    [ObservableProperty] private ReceivedMessageInfo? _selectedLockedMessage;
    [ObservableProperty] private string? _lockedMessageValidationMessage;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSessionScoped))]
    [NotifyPropertyChangedFor(nameof(SessionScopeLabel))]
    private string? _scopedSessionId;

    public ObservableCollection<MessageInfo> Messages { get; } = [];
    public ObservableCollection<MessageInfo> FilteredMessages { get; } = [];
    public ObservableCollection<MessageInfo> SelectedMessages { get; } = [];
    public ObservableCollection<ReceivedMessageInfo> LockedMessages { get; } = [];

    public PaginationState Pagination { get; } = new();
    private readonly MessagePageCache _pageCache = new();
    private string? _currentEntityName;
    private string? _currentSubscription;
    private bool _currentDeadLetter;
    private bool _currentRequiresSession;
    private long _knownTotalCount;
    private long _scopedKnownActiveCount;
    private long _scopedKnownDeadLetterCount;
    private long? _nextFromSequenceNumber;
    private CancellationTokenSource? _messageFilterCts;
    // The newest load or receive owns IsLoadingMessages. Results of an older one must be dropped,
    // or messages of one entity appear under another.
    private CancellationTokenSource? _activeLoad;
    private LoadTarget? _activeLoadTarget;
    private LoadTarget? _lockedMessagesTarget;
    private const int MessageFilterDebounceMilliseconds = 150;

    public bool HasSelectedMessages => SelectedMessages.Count > 0;
    public int SelectedMessagesCount => SelectedMessages.Count;
    public bool CanResubmitDeadLetters => HasSelectedMessages && _getShowDeadLetter();
    public bool IsSessionScoped => !string.IsNullOrWhiteSpace(ScopedSessionId);
    public string? SessionScopeLabel => IsSessionScoped ? $"Session: {ScopedSessionId}" : null;

    public bool IsMessageBodyJson
    {
        get
        {
            if (SelectedMessage?.Body == null) return false;
            var trimmed = SelectedMessage.Body.Trim();
            return (trimmed.StartsWith("{") && trimmed.EndsWith("}")) ||
                   (trimmed.StartsWith("[") && trimmed.EndsWith("]"));
        }
    }

    public bool IsMessageBodyXml
    {
        get
        {
            if (SelectedMessage?.Body == null) return false;
            var trimmed = SelectedMessage.Body.Trim();
            return trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) ||
                   (trimmed.StartsWith("<") && trimmed.Contains("</") && trimmed.EndsWith(">"));
        }
    }

    public string? FormattedMessageBody
    {
        get
        {
            if (SelectedMessage?.Body == null) return null;
            if (!IsMessageBodyJson) return SelectedMessage.Body;

            try
            {
                var jsonDoc = System.Text.Json.JsonDocument.Parse(SelectedMessage.Body);
                return System.Text.Json.JsonSerializer.Serialize(jsonDoc.RootElement,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
            catch
            {
                return SelectedMessage.Body;
            }
        }
    }

    public string? FormattedApplicationProperties
    {
        get
        {
            if (SelectedMessage?.Properties == null || SelectedMessage.Properties.Count == 0)
                return null;

            try
            {
                return System.Text.Json.JsonSerializer.Serialize(SelectedMessage.Properties,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
            catch
            {
                return string.Join("\n", SelectedMessage.Properties.Select(p => $"{p.Key}: {p.Value}"));
            }
        }
    }

    public MessageOperationsViewModel(
        Func<IServiceBusOperations?> getOperations,
        IPreferencesService preferencesService,
        ILogSink logSink,
        Func<string?> getEntityName,
        Func<string?> getSubscriptionName,
        Func<bool> getRequiresSession,
        Func<bool> getShowDeadLetter,
        Func<long> getKnownMessageCount,
        Action<string> setStatus,
        ICorrelationMessageCatalog? correlationCatalog = null,
        Func<CorrelationSourceContext?>? getCorrelationContext = null)
    {
        _getOperations = getOperations;
        _preferencesService = preferencesService;
        _logSink = logSink;
        _getEntityName = getEntityName;
        _getSubscriptionName = getSubscriptionName;
        _getRequiresSession = getRequiresSession;
        _getShowDeadLetter = getShowDeadLetter;
        _getKnownMessageCount = getKnownMessageCount;
        _setStatus = setStatus;
        _correlationCatalog = correlationCatalog;
        _getCorrelationContext = getCorrelationContext;

        SelectedMessages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSelectedMessages));
            OnPropertyChanged(nameof(SelectedMessagesCount));
            OnPropertyChanged(nameof(CanResubmitDeadLetters));
        };

        // Subscribe to Pagination property changes to update command CanExecute
        Pagination.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PaginationState.CanGoNext))
            {
                OnPropertyChanged(nameof(CanLoadNextPage));
                LoadNextPageCommand.NotifyCanExecuteChanged();
            }
            else if (e.PropertyName == nameof(PaginationState.CanGoPrevious))
            {
                OnPropertyChanged(nameof(CanLoadPreviousPage));
                LoadPreviousPageCommand.NotifyCanExecuteChanged();
            }
        };
    }

    partial void OnIsMultiSelectModeChanged(bool value)
    {
        if (!value)
        {
            SelectedMessages.Clear();
            SelectionVersion++;
        }
    }

    partial void OnMessageSearchTextChanged(string value)
    {
        _ = value;
        DebounceApplyMessageFilter();
    }

    private void ApplyMessageFilter()
    {
        FilteredMessages.Clear();

        var searchText = MessageSearchText.Trim();
        var hasSearch = !string.IsNullOrWhiteSpace(searchText);
        var isSequenceSearch = long.TryParse(searchText, out var sequenceNumberSearch);

        foreach (var message in Messages)
        {
            if (!hasSearch || MessageMatchesSearch(message, searchText, isSequenceSearch, sequenceNumberSearch))
            {
                FilteredMessages.Add(message);
            }
        }
    }

    private static bool MessageMatchesSearch(
        MessageInfo message,
        string searchText,
        bool isSequenceSearch,
        long sequenceNumberSearch)
    {
        if (isSequenceSearch && message.SequenceNumber == sequenceNumberSearch)
            return true;

        return (message.MessageId?.Contains(searchText, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (message.Body?.Contains(searchText, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (message.CorrelationId?.Contains(searchText, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (message.Subject?.Contains(searchText, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (message.DeadLetterReason?.Contains(searchText, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void DebounceApplyMessageFilter()
    {
        var previousCts = Interlocked.Exchange(ref _messageFilterCts, null);
        previousCts?.Cancel();
        previousCts?.Dispose();

        if (string.IsNullOrWhiteSpace(MessageSearchText))
        {
            ApplyMessageFilter();
            return;
        }

        var cts = new CancellationTokenSource();
        _messageFilterCts = cts;
        _ = DebounceApplyMessageFilterAsync(cts.Token);
    }

    private async Task DebounceApplyMessageFilterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(MessageFilterDebounceMilliseconds, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!ct.IsCancellationRequested)
            {
                ApplyMessageFilter();
            }
        }, DispatcherPriority.Background);
    }

    [RelayCommand]
    public void ClearMessageSearch() => MessageSearchText = "";

    private sealed record LoadTarget(string? EntityName, string? Subscription, bool DeadLetter, string? SessionId);

    private LoadTarget GetCurrentTarget() =>
        new(_getEntityName(), _getSubscriptionName(), _getShowDeadLetter(), ScopedSessionId);

    private CancellationTokenSource BeginLoad(LoadTarget target, CancellationToken ct = default)
    {
        _activeLoad?.Cancel();
        _activeLoad = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeLoadTarget = target;
        IsLoadingMessages = true;
        return _activeLoad;
    }

    private void EndLoad(CancellationTokenSource load)
    {
        if (_activeLoad == load)
        {
            CancelLoad();
        }

        load.Dispose();
    }

    private void CancelLoad()
    {
        var load = _activeLoad;
        _activeLoad = null;
        _activeLoadTarget = null;
        load?.Cancel();
        IsLoadingMessages = false;
    }

    [RelayCommand]
    public async Task LoadMessagesAsync(CancellationToken ct = default)
    {
        var entityName = _getEntityName();
        if (entityName == null) return;

        if (IsLoadingMessages && _activeLoadTarget == GetCurrentTarget())
        {
            return;
        }

        var knownCount = IsSessionScoped
            ? (_getShowDeadLetter() ? _scopedKnownDeadLetterCount : _scopedKnownActiveCount)
            : _getKnownMessageCount();
        await LoadFirstPageAsync(entityName, _getSubscriptionName(), _getShowDeadLetter(), _getRequiresSession(), knownCount, ct);
    }

    [RelayCommand]
    public async Task ReceiveLockedMessagesAsync()
    {
        if (IsLoadingMessages)
        {
            return;
        }

        var operations = _getOperations();
        var entityName = _getEntityName();
        if (operations == null || entityName == null)
        {
            return;
        }

        var target = GetCurrentTarget();
        var load = BeginLoad(target);
        LockedMessageValidationMessage = null;
        try
        {
            if (IsSessionScoped)
            {
                // The old lease still holds this session's lock
                await ReleaseLockedMessagesAsync();
            }

            var messages = await operations.ReceiveMessagesAsync(
                entityName,
                _getSubscriptionName(),
                _preferencesService.MessagesPerPage,
                _getShowDeadLetter(),
                _getRequiresSession(),
                ScopedSessionId);
            if (_activeLoad != load)
            {
                await ReleaseLeasesAsync(messages);
                return;
            }

            await ReplaceLockedMessagesAsync(messages, target);
            _setStatus($"Received {messages.Count} locked message(s)");
        }
        catch (Exception) when (_activeLoad != load)
        {
            // Another entity was selected meanwhile
        }
        catch (Exception ex)
        {
            LockedMessageValidationMessage = ex.Message;
            _setStatus($"Error receiving locked messages: {ex.Message}");
        }
        finally
        {
            EndLoad(load);
        }
    }

    [RelayCommand]
    public async Task ReceiveDeferredMessagesAsync()
    {
        if (IsLoadingMessages)
        {
            return;
        }

        var operations = _getOperations();
        var entityName = _getEntityName();
        if (operations == null || entityName == null)
        {
            return;
        }

        if (!TryParseSequenceNumbers(DeferredSequenceNumbersText, out var sequenceNumbers))
        {
            LockedMessageValidationMessage = "Enter one or more sequence numbers";
            return;
        }

        var target = GetCurrentTarget();
        var load = BeginLoad(target);
        LockedMessageValidationMessage = null;
        try
        {
            if (IsSessionScoped)
            {
                // The old lease still holds this session's lock
                await ReleaseLockedMessagesAsync();
            }

            var messages = await operations.ReceiveDeferredMessagesAsync(
                entityName,
                _getSubscriptionName(),
                sequenceNumbers,
                _getRequiresSession(),
                ScopedSessionId);
            if (_activeLoad != load)
            {
                await ReleaseLeasesAsync(messages);
                return;
            }

            await ReplaceLockedMessagesAsync(messages, target);
            _setStatus($"Received {messages.Count} deferred message(s)");
        }
        catch (Exception) when (_activeLoad != load)
        {
            // Another entity was selected meanwhile
        }
        catch (Exception ex)
        {
            LockedMessageValidationMessage = ex.Message;
            _setStatus($"Error receiving deferred messages: {ex.Message}");
        }
        finally
        {
            EndLoad(load);
        }
    }

    [RelayCommand]
    public async Task CompleteLockedMessageAsync(ReceivedMessageInfo? message = null)
    {
        var target = message ?? SelectedLockedMessage;
        var operations = _getOperations();
        if (operations == null || target == null)
        {
            return;
        }

        try
        {
            await operations.CompleteMessageAsync(target);
            RemoveLockedMessage(target);
            _setStatus("Message completed");
        }
        catch (Exception ex)
        {
            _setStatus($"Unable to complete message: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task AbandonLockedMessageAsync(ReceivedMessageInfo? message = null)
    {
        var target = message ?? SelectedLockedMessage;
        var operations = _getOperations();
        if (operations == null || target == null)
        {
            return;
        }

        try
        {
            await operations.AbandonMessageAsync(target);
            RemoveLockedMessage(target);
            _setStatus("Message abandoned");
        }
        catch (Exception ex)
        {
            _setStatus($"Unable to abandon message: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task DeadLetterLockedMessageAsync(ReceivedMessageInfo? message = null)
    {
        var target = message ?? SelectedLockedMessage;
        var operations = _getOperations();
        if (operations == null || target == null)
        {
            return;
        }

        try
        {
            await operations.DeadLetterMessageAsync(target, "Dead-lettered from BusLane");
            RemoveLockedMessage(target);
            _setStatus("Message dead-lettered");
        }
        catch (Exception ex)
        {
            _setStatus($"Unable to dead-letter message: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task DeferLockedMessageAsync(ReceivedMessageInfo? message = null)
    {
        var target = message ?? SelectedLockedMessage;
        var operations = _getOperations();
        if (operations == null || target == null)
        {
            return;
        }

        try
        {
            await operations.DeferMessageAsync(target);
            RemoveLockedMessage(target);
            _setStatus($"Message deferred at sequence {target.Message.SequenceNumber}");
        }
        catch (Exception ex)
        {
            _setStatus($"Unable to defer message: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task RenewLockedMessageAsync(ReceivedMessageInfo? message = null)
    {
        var target = message ?? SelectedLockedMessage;
        var operations = _getOperations();
        if (operations == null || target == null)
        {
            return;
        }

        try
        {
            var lockedUntil = await operations.RenewMessageLockAsync(target);
            ReplaceLockedMessage(target, target.WithLockedUntil(lockedUntil));
            _setStatus("Message lock renewed");
        }
        catch (Exception ex)
        {
            _setStatus($"Unable to renew message lock: {ex.Message}");
        }
    }

    public async Task LoadFirstPageAsync(
        string entityName,
        string? subscription,
        bool deadLetter,
        bool requiresSession,
        long knownTotalCount = 0,
        CancellationToken ct = default)
    {
        var operations = _getOperations();
        if (operations == null) return;

        var entityDisplay = GetEntityDisplayName();

        var target = new LoadTarget(entityName, subscription, deadLetter, ScopedSessionId);
        var load = BeginLoad(target, ct);
        _setStatus("Loading messages...");
        _logSink.Log(new LogEntry(
            DateTime.UtcNow,
            LogSource.ServiceBus,
            LogLevel.Info,
            $"Loading messages from {entityDisplay}..."));

        try
        {
            // Store current context for pagination
            _currentEntityName = entityName;
            _currentSubscription = subscription;
            _currentDeadLetter = deadLetter;
            _currentRequiresSession = requiresSession;
            _knownTotalCount = knownTotalCount;

            // Clear cache and reset pagination
            _pageCache.Clear();
            Pagination.Reset();
            Messages.Clear();
            FilteredMessages.Clear();
            SelectedMessages.Clear();
            SelectedMessage = null;
            _nextFromSequenceNumber = null;

            if (LockedMessages.Count > 0 && _lockedMessagesTarget != target)
            {
                await ReleaseLockedMessagesAsync();
            }

            // Load first page
            var page1Result = await LoadPageAsync(1, null, load.Token);
            if (_activeLoad != load)
            {
                return;
            }

            var page1Messages = page1Result.Messages;
            _nextFromSequenceNumber = page1Result.NextFromSequenceNumber;

            if (page1Messages.Any())
            {
                _pageCache.StorePage(1, page1Messages);
                DisplayPage(1);
                var hasMore = DetermineHasMoreMessages(1, page1Messages.Count);
                UpdatePaginationState(1, page1Messages.Count, hasMore);

                _setStatus($"Loaded {page1Messages.Count} messages");
                _logSink.Log(new LogEntry(
                    DateTime.UtcNow,
                    LogSource.ServiceBus,
                    LogLevel.Info,
                    $"Loaded {page1Messages.Count} messages from {entityDisplay}"));
            }
            else
            {
                _setStatus("No messages found");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (_activeLoad != load)
        {
            // A newer load took over and reports its own status
        }
        catch (Azure.Messaging.ServiceBus.ServiceBusException sbEx) when (sbEx.Reason == Azure.Messaging.ServiceBus.ServiceBusFailureReason.MessagingEntityNotFound)
        {
            var errorMsg = $"Entity '{entityName}' not found";
            _setStatus($"Error: {errorMsg}. Ensure you have 'Azure Service Bus Data Receiver' role assigned.");
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.ServiceBus,
                LogLevel.Error,
                errorMsg,
                sbEx.Message));
        }
        catch (Azure.Messaging.ServiceBus.ServiceBusException sbEx)
        {
            var errorMsg = $"Failed to load messages: {sbEx.Reason}";
            _setStatus($"Error: {sbEx.Reason} - {sbEx.Message}");
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.ServiceBus,
                LogLevel.Error,
                errorMsg,
                sbEx.Message));
        }
        catch (Exception ex)
        {
            var errorMsg = $"Failed to load messages";
            _setStatus($"Error: {ex.Message}");
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.ServiceBus,
                LogLevel.Error,
                errorMsg,
                ex.Message));
        }
        finally
        {
            EndLoad(load);
        }
    }

    [RelayCommand(CanExecute = nameof(CanLoadNextPage))]
    private async Task LoadNextPageAsync()
    {
        if (IsLoadingMessages || _getOperations() == null)
        {
            return;
        }

        var load = BeginLoad(new LoadTarget(_currentEntityName, _currentSubscription, _currentDeadLetter, ScopedSessionId));

        _setStatus("Loading next page...");

        try
        {
            var nextPage = Pagination.CurrentPage + 1;

            if (_pageCache.HasPage(nextPage))
            {
                var cachedPageMessages = _pageCache.GetPage(nextPage);
                DisplayPage(nextPage);

                var hasMoreFromCache = DetermineHasMoreMessages(nextPage, cachedPageMessages.Count);
                UpdatePaginationState(nextPage, cachedPageMessages.Count, hasMoreFromCache);
                _setStatus($"Showing page {nextPage}");
                return;
            }

            var fromSequenceNumber = _nextFromSequenceNumber;

            var pageResult = await LoadPageAsync(nextPage, fromSequenceNumber, load.Token);
            if (_activeLoad != load)
            {
                return;
            }

            var pageMessages = pageResult.Messages;

            if (pageMessages.Any())
            {
                // Check if we actually got unseen messages (not already cached)
                var cachedSequenceNumbers = _pageCache.GetCachedSequenceNumbers();
                var gotNewMessages = pageMessages.Any(m => !cachedSequenceNumbers.Contains(m.SequenceNumber));

                if (!gotNewMessages)
                {
                    var fallbackMessages = await LoadNextPageFromStartFallbackAsync(cachedSequenceNumbers, load.Token);
                    if (_activeLoad != load)
                    {
                        return;
                    }

                    if (!fallbackMessages.Any())
                    {
                        Pagination.CanGoNext = false;
                        _setStatus("No more messages");
                        return;
                    }

                    _nextFromSequenceNumber = null;
                    _pageCache.StorePage(nextPage, fallbackMessages);
                    DisplayPage(nextPage);
                    var fallbackHasMore = DetermineHasMoreMessages(nextPage, fallbackMessages.Count);
                    UpdatePaginationState(nextPage, fallbackMessages.Count, fallbackHasMore);
                    _setStatus($"Loaded page {nextPage}");
                    return;
                }

                _nextFromSequenceNumber = pageResult.NextFromSequenceNumber;
                _pageCache.StorePage(nextPage, pageMessages);
                DisplayPage(nextPage);
                var hasMore = DetermineHasMoreMessages(nextPage, pageMessages.Count);

                UpdatePaginationState(nextPage, pageMessages.Count, hasMore);

                _setStatus($"Loaded page {nextPage}");
            }
            else
            {
                var fallbackMessages = await LoadNextPageFromStartFallbackAsync(_pageCache.GetCachedSequenceNumbers(), load.Token);
                if (_activeLoad != load)
                {
                    return;
                }

                if (fallbackMessages.Any())
                {
                    _nextFromSequenceNumber = null;
                    _pageCache.StorePage(nextPage, fallbackMessages);
                    DisplayPage(nextPage);
                    var fallbackHasMore = DetermineHasMoreMessages(nextPage, fallbackMessages.Count);
                    UpdatePaginationState(nextPage, fallbackMessages.Count, fallbackHasMore);
                    _setStatus($"Loaded page {nextPage}");
                    return;
                }

                Pagination.CanGoNext = false;
                _setStatus("No more messages");
            }
        }
        catch (Exception) when (_activeLoad != load)
        {
            // A newer load took over and reports its own status
        }
        catch (Exception ex)
        {
            _setStatus($"Error loading page: {ex.Message}");
            _logSink.Log(new LogEntry(
                DateTime.UtcNow,
                LogSource.ServiceBus,
                LogLevel.Error,
                "Failed to load next page",
                ex.Message));
        }
        finally
        {
            EndLoad(load);
        }
    }

    public bool CanLoadNextPage => Pagination.CanGoNext;

    [RelayCommand(CanExecute = nameof(CanLoadPreviousPage))]
    private void LoadPreviousPage()
    {
        if (Pagination.CanGoPrevious)
        {
            Pagination.GoToPreviousPage();
            var currentPage = Pagination.CurrentPage;
            var currentPageMessages = _pageCache.GetPage(currentPage);
            DisplayPage(currentPage);

            var hasMore = DetermineHasMoreMessages(currentPage, currentPageMessages.Count);
            UpdatePaginationState(currentPage, currentPageMessages.Count, hasMore);

            _setStatus($"Showing page {Pagination.CurrentPage}");
        }
    }

    public bool CanLoadPreviousPage => Pagination.CanGoPrevious;

    private async Task<PageLoadResult> LoadPageAsync(
        int pageNumber,
        long? fromSequenceNumber,
        CancellationToken ct = default)
    {
        var operations = _getOperations();
        if (operations == null) return new PageLoadResult(new List<MessageInfo>().AsReadOnly(), fromSequenceNumber);

        var count = _preferencesService.MessagesPerPage;
        var messages = (await operations.PeekMessagesAsync(
            _currentEntityName!,
            _currentSubscription,
            count,
            fromSequenceNumber,
            _currentDeadLetter,
            _currentRequiresSession,
            ScopedSessionId,
            ct)).ToList();

        var nextFrom = fromSequenceNumber;
        if (messages.Count > 0)
        {
            var maxSequenceNumber = messages.Max(static m => m.SequenceNumber);
            if (maxSequenceNumber < long.MaxValue)
            {
                nextFrom = maxSequenceNumber + 1;
            }
        }

        messages.Sort((left, right) => CompareMessageOrder(left, right, SortDescending));

        return new PageLoadResult(messages.AsReadOnly(), nextFrom);
    }

    internal static int CompareMessageOrder(MessageInfo left, MessageInfo right, bool sortDescending)
    {
        var primary = sortDescending
            ? right.EnqueuedTime.CompareTo(left.EnqueuedTime)
            : left.EnqueuedTime.CompareTo(right.EnqueuedTime);

        if (primary != 0)
        {
            return primary;
        }

        return sortDescending
            ? right.SequenceNumber.CompareTo(left.SequenceNumber)
            : left.SequenceNumber.CompareTo(right.SequenceNumber);
    }

    private sealed record PageLoadResult(IReadOnlyList<MessageInfo> Messages, long? NextFromSequenceNumber);

    // One sequence-number cursor cannot page across several sessions without skipping
    // messages, so unscoped session peeks stop at page 1; scope to a session to page further.
    private bool IsUnscopedSessionPeek => _currentRequiresSession && !_currentDeadLetter && !IsSessionScoped;

    private void UpdatePaginationState(int currentPage, int currentPageMessageCount, bool hasMoreMessages)
    {
        if (_knownTotalCount > 0 && !IsUnscopedSessionPeek)
        {
            Pagination.UpdatePageInfoWithTotal(
                currentPage,
                _preferencesService.MessagesPerPage,
                _knownTotalCount);
            return;
        }

        Pagination.UpdatePageInfo(
            currentPage,
            _preferencesService.MessagesPerPage,
            currentPageMessageCount,
            hasMoreMessages);
    }

    private bool DetermineHasMoreMessages(int currentPage, int currentPageMessageCount)
    {
        if (_pageCache.HasPage(currentPage + 1))
        {
            return true;
        }

        if (IsUnscopedSessionPeek)
        {
            return false;
        }

        // Be optimistic. We verify the actual end when a next-page fetch produces
        // no unseen messages.
        return currentPageMessageCount > 0;
    }

    private async Task<IReadOnlyList<MessageInfo>> LoadNextPageFromStartFallbackAsync(HashSet<long> cachedSequenceNumbers, CancellationToken ct)
    {
        var operations = _getOperations();
        if (operations == null)
        {
            return new List<MessageInfo>().AsReadOnly();
        }

        var scanCount = _pageCache.GetTotalCachedMessages() + _preferencesService.MessagesPerPage;

        var messages = await operations.PeekMessagesAsync(
            _currentEntityName!,
            _currentSubscription,
            scanCount,
            null,
            _currentDeadLetter,
            _currentRequiresSession,
            ScopedSessionId,
            ct);

        var ordered = SortDescending
            ? messages.OrderByDescending(m => m.EnqueuedTime)
            : messages.OrderBy(m => m.EnqueuedTime);

        var nextPage = ordered
            .Where(m => !cachedSequenceNumbers.Contains(m.SequenceNumber))
            .Take(_preferencesService.MessagesPerPage)
            .ToList();

        return nextPage.AsReadOnly();
    }

    private void DisplayPage(int pageNumber)
    {
        // Use Invoke to ensure UI updates happen synchronously
        // This prevents race conditions where pagination shows but messages don't
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            DisplayPageCore(pageNumber);
        }
        else
        {
            Dispatcher.UIThread.Invoke(() => DisplayPageCore(pageNumber));
        }
    }

    private void DisplayPageCore(int pageNumber)
    {
        Messages.Clear();
        FilteredMessages.Clear();
        SelectedMessages.Clear();
        SelectedMessage = null;

        var pageMessages = _pageCache.GetPage(pageNumber);

        foreach (var message in pageMessages)
        {
            Messages.Add(message);
        }

        var correlationContext = _getCorrelationContext?.Invoke();
        if (_correlationCatalog != null && correlationContext != null)
        {
            _correlationCatalog.AddRange(pageMessages.Select(
                message => CorrelationMessageFactory.FromLoaded(message, correlationContext)));
        }

        ApplyMessageFilter();
    }

    private async Task ReleaseLockedMessagesAsync()
    {
        var messages = LockedMessages.ToList();
        LockedMessages.Clear();
        SelectedLockedMessage = null;
        _lockedMessagesTarget = null;
        await ReleaseLeasesAsync(messages);
    }

    private static async Task ReleaseLeasesAsync(IReadOnlyList<ReceivedMessageInfo> messages)
    {
        foreach (var lease in messages.Select(message => message.SessionReceiverLease).OfType<SessionReceiverLease>().Distinct())
        {
            try
            {
                await lease.DisposeAsync();
            }
            catch (Exception ex)
            {
                // The broker releases the lock by itself when it expires
                Log.Debug(ex, "Failed to release a session lock");
            }
        }
    }

    private async Task ReplaceLockedMessagesAsync(IReadOnlyList<ReceivedMessageInfo> messages, LoadTarget target)
    {
        await ReleaseLockedMessagesAsync();
        _lockedMessagesTarget = target;
        foreach (var message in messages)
        {
            LockedMessages.Add(message);
        }

        SelectedLockedMessage = LockedMessages.FirstOrDefault();
    }

    private void RemoveLockedMessage(ReceivedMessageInfo message)
    {
        LockedMessages.Remove(message);
        if (SelectedLockedMessage == message)
        {
            SelectedLockedMessage = LockedMessages.FirstOrDefault();
        }
    }

    private void ReplaceLockedMessage(ReceivedMessageInfo oldMessage, ReceivedMessageInfo newMessage)
    {
        var index = LockedMessages.IndexOf(oldMessage);
        if (index < 0)
        {
            return;
        }

        LockedMessages[index] = newMessage;
        if (SelectedLockedMessage == oldMessage)
        {
            SelectedLockedMessage = newMessage;
        }
    }

    private static bool TryParseSequenceNumbers(string text, out IReadOnlyList<long> sequenceNumbers)
    {
        var values = new List<long>();
        foreach (var token in text.Split([',', '\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(token, out var sequenceNumber) || sequenceNumber < 0)
            {
                sequenceNumbers = [];
                return false;
            }

            values.Add(sequenceNumber);
        }

        sequenceNumbers = values.Distinct().ToList();
        return sequenceNumbers.Count > 0;
    }

    public void SelectMessage(MessageInfo message) => SelectedMessage = message;

    public void OpenSessionScope(string sessionId, long knownTotalCount = 0, long knownDeadLetterCount = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ScopedSessionId = sessionId;
        _scopedKnownActiveCount = knownTotalCount;
        _scopedKnownDeadLetterCount = knownDeadLetterCount;
    }

    [RelayCommand]
    public void ClearSessionScope()
    {
        CancelLoad();
        ScopedSessionId = null;
        _scopedKnownActiveCount = 0;
        _scopedKnownDeadLetterCount = 0;
        _nextFromSequenceNumber = null;
        _pageCache.Clear();
        Pagination.Reset();
        Messages.Clear();
        FilteredMessages.Clear();
        SelectedMessages.Clear();
        SelectedMessage = null;
        IsMultiSelectMode = false;
    }

    public void ClearSelectedMessage() => SelectedMessage = null;

    public void ToggleMultiSelectMode()
    {
        IsMultiSelectMode = !IsMultiSelectMode;
        if (!IsMultiSelectMode) SelectedMessages.Clear();
    }

    public void ToggleMessageSelection(MessageInfo message)
    {
        if (SelectedMessages.Contains(message))
            SelectedMessages.Remove(message);
        else
            SelectedMessages.Add(message);
        SelectionVersion++;
    }

    public void SelectAllMessages()
    {
        SelectedMessages.Clear();
        foreach (var msg in FilteredMessages)
            SelectedMessages.Add(msg);
        SelectionVersion++;
    }

    public void DeselectAllMessages()
    {
        SelectedMessages.Clear();
        SelectionVersion++;
    }

    public void SetSortOrder(bool descending)
    {
        if (SortDescending == descending) return;

        SortDescending = descending;
        ApplySorting();
    }

    private void ApplySorting()
    {
        if (Messages.Count == 0) return;

        var sorted = SortDescending
            ? Messages.OrderByDescending(m => m.EnqueuedTime).ToList()
            : Messages.OrderBy(m => m.EnqueuedTime).ToList();

        Messages.Clear();
        foreach (var m in sorted)
            Messages.Add(m);

        ApplyMessageFilter();
    }

    public async Task CopyMessageBodyAsync(MessageInfo? message = null)
    {
        var text = ResolveCopyMessageBody(message, FormattedMessageBody);
        if (text == null) return;

        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            var clipboard = desktop.MainWindow?.Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(text);
            }
        }
    }

    internal static string? ResolveCopyMessageBody(MessageInfo? message, string? formattedMessageBody)
    {
        return message != null ? message.Body : formattedMessageBody;
    }

    /// <summary>
    /// Clears all message state.
    /// </summary>
    public void Clear()
    {
        _messageFilterCts?.Cancel();
        _messageFilterCts?.Dispose();
        _messageFilterCts = null;

        CancelLoad();
        _ = ReleaseLockedMessagesAsync();
        Messages.Clear();
        FilteredMessages.Clear();
        SelectedMessages.Clear();
        SelectedMessage = null;
        IsMultiSelectMode = false;
        ScopedSessionId = null;
        _scopedKnownActiveCount = 0;
        _scopedKnownDeadLetterCount = 0;
        MessageSearchText = "";
        _pageCache.Clear();
        Pagination.Reset();
    }
}
