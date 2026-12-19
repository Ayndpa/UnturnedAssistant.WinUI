using Steamworks;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public sealed class SteamWorkshopService
{
    public const uint UnturnedAppId = 304930;
    private const long PreviewMaxBytes = 1024 * 1024;
    private const int PageSize = 50;
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(30);

    public static readonly string[] PresetTags =
    [
        "Map", "Localization", "Object", "Item", "Vehicle", "Skin", "Mod", "Server"
    ];

    private readonly object _initLock = new();
    private readonly object _pumpLock = new();
    private readonly SemaphoreSlim _uploadLock = new(1, 1);
    private bool _initialized;

    public bool IsInitialized
    {
        get
        {
            lock (_initLock) return _initialized;
        }
    }

    private void EnsureConnected()
    {
        lock (_initLock)
        {
            if (_initialized) return;

            Environment.SetEnvironmentVariable("SteamAppId", UnturnedAppId.ToString());
            Environment.SetEnvironmentVariable("SteamGameId", UnturnedAppId.ToString());

            var initResult = SteamAPI.InitEx(out var initErr);
            if (initResult != ESteamAPIInitResult.k_ESteamAPIInitResult_OK)
            {
                var detail = string.IsNullOrWhiteSpace(initErr) ? initResult.ToString() : initErr.Trim();
                throw new InvalidOperationException(
                    $"无法连接 Steam，请确认 Steam 客户端已启动并登录拥有 Unturned 的账号。（{detail}）");
            }

            _initialized = true;
        }
    }

    public void Shutdown()
    {
        lock (_initLock)
        {
            if (!_initialized) return;
            try
            {
                SteamAPI.Shutdown();
            }
            catch { }
            finally
            {
                _initialized = false;
            }
        }
    }

    private T WaitCallResult<T>(Func<SteamAPICall_t> startCall, TimeSpan timeout, Action? onTick = null, CancellationToken ct = default)
        where T : struct
    {
        EnsureConnected();

        var completed = false;
        var ioFailed = false;
        T result = default;

        using var callResult = CallResult<T>.Create((res, ioFailure) =>
        {
            result = res;
            ioFailed = ioFailure;
            completed = true;
        });

        var handle = startCall();
        if (handle == SteamAPICall_t.Invalid)
        {
            throw new InvalidOperationException("Steam API 调用未能发起（返回无效句柄）。");
        }

        callResult.Set(handle);

        var start = DateTime.UtcNow;
        while (!completed)
        {
            ct.ThrowIfCancellationRequested();

            lock (_pumpLock)
            {
                SteamAPI.RunCallbacks();
            }

            if (completed) break;

            if (DateTime.UtcNow - start > timeout)
            {
                throw new TimeoutException("等待 Steam 响应超时，请稍后重试。");
            }

            onTick?.Invoke();
            Thread.Sleep(50);
        }

        if (ioFailed)
        {
            throw new InvalidOperationException("与 Steam 通信时发生 I/O 错误，请检查 Steam 客户端连接状态。");
        }

        return result;
    }

    public Task<WorkshopSteamStatus> GetStatusAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            EnsureConnected();
            return new WorkshopSteamStatus
            {
                Name = SteamFriends.GetPersonaName() ?? string.Empty,
                SteamId = SteamUser.GetSteamID().m_SteamID.ToString(),
            };
        }, ct);
    }

    public Task<List<WorkshopItemInfo>> GetMyItemsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            EnsureConnected();
            var accountId = SteamUser.GetSteamID().GetAccountID();
            var appId = new AppId_t(UnturnedAppId);
            var all = new List<WorkshopItemInfo>();

            for (uint page = 1; ; page++)
            {
                ct.ThrowIfCancellationRequested();
                var query = SteamUGC.CreateQueryUserUGCRequest(
                    accountId,
                    EUserUGCList.k_EUserUGCList_Published,
                    EUGCMatchingUGCType.k_EUGCMatchingUGCType_Items,
                    EUserUGCListSortOrder.k_EUserUGCListSortOrder_LastUpdatedDesc,
                    appId,
                    appId,
                    page);

                var (items, total) = RunQuery(query, ct);
                all.AddRange(items);
                if (items.Count < PageSize || all.Count >= total)
                {
                    break;
                }
            }

            return all;
        }, ct);
    }

    public Task<List<WorkshopItemInfo>> GetSubscriptionsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            EnsureConnected();
            var count = SteamUGC.GetNumSubscribedItems();
            if (count == 0)
            {
                return new List<WorkshopItemInfo>();
            }

            var rawIds = new PublishedFileId_t[count];
            var actual = SteamUGC.GetSubscribedItems(rawIds, count);
            var ids = rawIds.Take((int)actual).Select(f => f.m_PublishedFileId).ToList();
            if (ids.Count == 0)
            {
                return new List<WorkshopItemInfo>();
            }

            var list = FetchItemsByIds(ids, ct);

            // Items Steam no longer returns (deleted / hidden) still show up locally.
            var existing = new HashSet<ulong>(list.Select(i => i.Id));
            foreach (var id in ids)
            {
                if (!existing.Contains(id))
                {
                    list.Add(new WorkshopItemInfo
                    {
                        Id = id,
                        Title = $"#{id}",
                        Visibility = "unknown",
                        Url = ItemUrl(id),
                    });
                }
            }

            foreach (var item in list)
            {
                item.Local = ReadLocalState(item.Id);
            }

            list.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            return list;
        }, ct);
    }

    public Task<List<(ulong Id, WorkshopLocalState State)>> GetLocalStatesAsync(IEnumerable<ulong> ids, CancellationToken ct = default)
    {
        var idList = ids.ToList();
        return Task.Run(() =>
        {
            EnsureConnected();
            lock (_pumpLock)
            {
                SteamAPI.RunCallbacks();
            }

            var result = new List<(ulong, WorkshopLocalState)>(idList.Count);
            foreach (var id in idList)
            {
                ct.ThrowIfCancellationRequested();
                result.Add((id, ReadLocalState(id)));
            }
            return result;
        }, ct);
    }

    public Task<ulong> SubscribeAsync(string itemRef, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var id = ParseItemRef(itemRef);
            var res = WaitCallResult<RemoteStorageSubscribePublishedFileResult_t>(
                () => SteamUGC.SubscribeItem(new PublishedFileId_t(id)),
                QueryTimeout,
                ct: ct);

            if (res.m_eResult != EResult.k_EResultOK)
            {
                throw new InvalidOperationException($"订阅失败：{res.m_eResult}");
            }

            return id;
        }, ct);
    }

    public Task UnsubscribeAsync(ulong id, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var res = WaitCallResult<RemoteStorageUnsubscribePublishedFileResult_t>(
                () => SteamUGC.UnsubscribeItem(new PublishedFileId_t(id)),
                QueryTimeout,
                ct: ct);

            if (res.m_eResult != EResult.k_EResultOK)
            {
                throw new InvalidOperationException($"取消订阅失败：{res.m_eResult}");
            }
        }, ct);
    }

    public Task DeleteItemAsync(ulong id, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var res = WaitCallResult<DeleteItemResult_t>(
                () => SteamUGC.DeleteItem(new PublishedFileId_t(id)),
                QueryTimeout,
                ct: ct);

            if (res.m_eResult != EResult.k_EResultOK)
            {
                throw new InvalidOperationException($"删除物品失败：{res.m_eResult}");
            }
        }, ct);
    }

    public Task DownloadItemAsync(ulong id, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            EnsureConnected();
            if (!SteamUGC.DownloadItem(new PublishedFileId_t(id), true))
            {
                throw new InvalidOperationException("Steam 拒绝启动下载（可能未订阅该物品或 ID 无效）。");
            }
        }, ct);
    }

    public async Task<WorkshopUploadResult> UploadAsync(
        WorkshopUploadRequest req,
        Action<WorkshopUploadProgress>? onProgress = null,
        Action<string>? onLog = null,
        CancellationToken ct = default)
    {
        if (!await _uploadLock.WaitAsync(0, ct))
        {
            throw new InvalidOperationException("当前已有一个上传任务正在进行中，请稍候。");
        }

        try
        {
            return await Task.Run(() => UploadInternal(req, onProgress, onLog, ct), ct);
        }
        finally
        {
            _uploadLock.Release();
        }
    }

    private WorkshopUploadResult UploadInternal(
        WorkshopUploadRequest req,
        Action<WorkshopUploadProgress>? onProgress,
        Action<string>? onLog,
        CancellationToken ct)
    {
        var (contentDir, previewPath) = ValidateUploadRequest(req);
        var visibility = ParseVisibility(req.Visibility);
        EnsureConnected();

        var appId = new AppId_t(UnturnedAppId);
        var needsLegal = false;
        PublishedFileId_t fileId;

        if (req.ItemId.HasValue)
        {
            fileId = new PublishedFileId_t(req.ItemId.Value);
        }
        else
        {
            onLog?.Invoke("正在创建新的创意工坊物品…");
            var created = WaitCallResult<CreateItemResult_t>(
                () => SteamUGC.CreateItem(appId, EWorkshopFileType.k_EWorkshopFileTypeCommunity),
                QueryTimeout,
                ct: ct);

            if (created.m_eResult != EResult.k_EResultOK)
            {
                throw new InvalidOperationException($"创建物品失败（CreateItem）：{created.m_eResult}");
            }

            fileId = created.m_nPublishedFileId;
            needsLegal |= created.m_bUserNeedsToAcceptWorkshopLegalAgreement;
            onLog?.Invoke($"已创建物品 ID: {fileId.m_PublishedFileId}");
        }

        var updateHandle = SteamUGC.StartItemUpdate(appId, fileId);
        if (updateHandle == UGCUpdateHandle_t.Invalid)
        {
            throw new InvalidOperationException("无法启动物品更新句柄（StartItemUpdate 返回无效）。");
        }

        SteamUGC.SetItemTitle(updateHandle, req.Title);
        SteamUGC.SetItemDescription(updateHandle, req.Description);
        SteamUGC.SetItemVisibility(updateHandle, visibility);

        var cleanTags = req.Tags
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        SteamUGC.SetItemTags(updateHandle, cleanTags);

        if (contentDir is not null)
        {
            SteamUGC.SetItemContent(updateHandle, contentDir);
            onLog?.Invoke($"正在上传内容目录：{contentDir}");
        }
        else
        {
            onLog?.Invoke($"正在更新物品 {fileId.m_PublishedFileId} 的信息（保留现有文件）…");
        }

        if (previewPath is not null)
        {
            SteamUGC.SetItemPreview(updateHandle, previewPath);
            onLog?.Invoke($"使用预览图：{previewPath}");
        }

        var changeNote = string.IsNullOrWhiteSpace(req.ChangeNote) ? null : req.ChangeNote;
        var lastStatus = EItemUpdateStatus.k_EItemUpdateStatusInvalid;
        ulong lastProcessed = ulong.MaxValue;
        ulong lastTotal = 0;

        var submitted = WaitCallResult<SubmitItemUpdateResult_t>(
            () => SteamUGC.SubmitItemUpdate(updateHandle, changeNote),
            UploadTimeout,
            onTick: () =>
            {
                var st = SteamUGC.GetItemUpdateProgress(updateHandle, out var processed, out var total);
                if (st != lastStatus || processed != lastProcessed || total != lastTotal)
                {
                    lastStatus = st;
                    lastProcessed = processed;
                    lastTotal = total;
                    onProgress?.Invoke(new WorkshopUploadProgress
                    {
                        Status = UpdateStatusName(st),
                        Processed = processed,
                        Total = total,
                    });
                }
            },
            ct: ct);

        if (submitted.m_eResult != EResult.k_EResultOK)
        {
            throw new InvalidOperationException(
                $"提交物品 {fileId.m_PublishedFileId} 更新失败（SubmitItemUpdate）：{submitted.m_eResult}");
        }

        needsLegal |= submitted.m_bUserNeedsToAcceptWorkshopLegalAgreement;

        return new WorkshopUploadResult
        {
            ItemId = fileId.m_PublishedFileId,
            Url = ItemUrl(fileId.m_PublishedFileId),
            NeedsLegalAgreement = needsLegal,
        };
    }

    private List<WorkshopItemInfo> FetchItemsByIds(List<ulong> ids, CancellationToken ct)
    {
        var all = new List<WorkshopItemInfo>();
        for (var i = 0; i < ids.Count; i += PageSize)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = ids.Skip(i).Take(PageSize).Select(id => new PublishedFileId_t(id)).ToArray();
            var query = SteamUGC.CreateQueryUGCDetailsRequest(chunk, (uint)chunk.Length);
            var (items, _) = RunQuery(query, ct);
            all.AddRange(items);
        }
        return all;
    }

    private (List<WorkshopItemInfo> Items, uint Total) RunQuery(UGCQueryHandle_t query, CancellationToken ct)
    {
        if (query == UGCQueryHandle_t.Invalid)
        {
            throw new InvalidOperationException("创建创意工坊查询失败。");
        }

        try
        {
            SteamUGC.SetReturnLongDescription(query, true);
            var res = WaitCallResult<SteamUGCQueryCompleted_t>(
                () => SteamUGC.SendQueryUGCRequest(query),
                QueryTimeout,
                ct: ct);

            if (res.m_eResult != EResult.k_EResultOK)
            {
                throw new InvalidOperationException($"查询创意工坊失败：{res.m_eResult}");
            }

            var items = new List<WorkshopItemInfo>((int)res.m_unNumResultsReturned);
            for (uint i = 0; i < res.m_unNumResultsReturned; i++)
            {
                if (!SteamUGC.GetQueryUGCResult(query, i, out var details))
                    continue;

                var id = details.m_nPublishedFileId.m_PublishedFileId;
                if (id == 0) continue;

                SteamUGC.GetQueryUGCPreviewURL(query, i, out var previewUrl, 1024);
                SteamUGC.GetQueryUGCStatistic(query, i, EItemStatistic.k_EItemStatistic_NumSubscriptions, out var subs);
                SteamUGC.GetQueryUGCStatistic(query, i, EItemStatistic.k_EItemStatistic_NumFavorites, out var favs);

                var tags = string.IsNullOrWhiteSpace(details.m_rgchTags)
                    ? new List<string>()
                    : details.m_rgchTags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

                items.Add(new WorkshopItemInfo
                {
                    Id = id,
                    Title = details.m_rgchTitle ?? string.Empty,
                    Description = details.m_rgchDescription ?? string.Empty,
                    PreviewUrl = string.IsNullOrWhiteSpace(previewUrl) ? null : previewUrl,
                    Tags = tags,
                    Visibility = VisibilityName(details.m_eVisibility),
                    TimeCreated = details.m_rtimeCreated,
                    TimeUpdated = details.m_rtimeUpdated,
                    FileSize = (uint)Math.Max(0, details.m_nFileSize),
                    Subscriptions = subs,
                    Favorites = favs,
                    Upvotes = details.m_unVotesUp,
                    Downvotes = details.m_unVotesDown,
                    Banned = details.m_bBanned,
                    Owner = details.m_ulSteamIDOwner.ToString(),
                    Url = ItemUrl(id),
                });
            }

            return (items, res.m_unTotalMatchingResults);
        }
        finally
        {
            SteamUGC.ReleaseQueryUGCRequest(query);
        }
    }

    private static WorkshopLocalState ReadLocalState(ulong id)
    {
        var f = new PublishedFileId_t(id);
        var state = (EItemState)SteamUGC.GetItemState(f);
        var hasInstall = SteamUGC.GetItemInstallInfo(f, out var sizeOnDisk, out var folder, 1024, out var timestamp);
        SteamUGC.GetItemDownloadInfo(f, out var downloaded, out var downloadTotal);

        return new WorkshopLocalState
        {
            Subscribed = state.HasFlag(EItemState.k_EItemStateSubscribed),
            Installed = state.HasFlag(EItemState.k_EItemStateInstalled),
            NeedsUpdate = state.HasFlag(EItemState.k_EItemStateNeedsUpdate),
            Downloading = state.HasFlag(EItemState.k_EItemStateDownloading),
            DownloadPending = state.HasFlag(EItemState.k_EItemStateDownloadPending),
            Folder = hasInstall && !string.IsNullOrWhiteSpace(folder) ? folder : null,
            SizeOnDisk = hasInstall ? sizeOnDisk : 0,
            LocalTimestamp = hasInstall ? timestamp : 0,
            Downloaded = downloaded,
            DownloadTotal = downloadTotal,
        };
    }

    public static ulong ParseItemRef(string input)
    {
        var s = input.Trim();
        if (ulong.TryParse(s, out var direct))
        {
            return direct;
        }

        foreach (var part in s.Split(['?', '&', '#'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("id=", StringComparison.OrdinalIgnoreCase))
            {
                var val = part[3..];
                if (ulong.TryParse(val, out var parsed))
                {
                    return parsed;
                }
            }
        }

        throw new ArgumentException($"无法识别创意工坊物品 ID 或链接：{s}");
    }

    private static (string? ContentDir, string? PreviewPath) ValidateUploadRequest(WorkshopUploadRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Title))
            throw new ArgumentException("请填写物品标题。");
        if (req.Title.Length > 128)
            throw new ArgumentException("标题长度不能超过 128 个字符。");
        if (req.Description.Length > 8000)
            throw new ArgumentException("描述长度不能超过 8000 个字符。");

        string? contentDir = null;
        if (string.IsNullOrWhiteSpace(req.ContentDir))
        {
            if (!req.ItemId.HasValue)
                throw new ArgumentException("新建物品必须选择一个内容文件夹。");
        }
        else
        {
            var full = Path.GetFullPath(req.ContentDir.Trim());
            if (!Directory.Exists(full))
                throw new ArgumentException($"找不到内容文件夹：{full}");
            if (!Directory.EnumerateFileSystemEntries(full).Any())
                throw new ArgumentException($"内容文件夹为空：{full}");
            contentDir = full;
        }

        string? previewPath = null;
        if (!string.IsNullOrWhiteSpace(req.PreviewPath))
        {
            var full = Path.GetFullPath(req.PreviewPath.Trim());
            if (!File.Exists(full))
                throw new ArgumentException($"找不到预览图文件：{full}");
            var len = new FileInfo(full).Length;
            if (len > PreviewMaxBytes)
                throw new ArgumentException($"预览图大小为 {len:N0} 字节，超出 Steam 的 1 MB 限制。");
            previewPath = full;
        }

        return (contentDir, previewPath);
    }

    private static ERemoteStoragePublishedFileVisibility ParseVisibility(string vis) =>
        vis.Trim().ToLowerInvariant() switch
        {
            "public" => ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPublic,
            "friends" or "friendsonly" => ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityFriendsOnly,
            "private" => ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPrivate,
            "unlisted" => ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityUnlisted,
            _ => throw new ArgumentException($"未知可见性选项：{vis}"),
        };

    private static string VisibilityName(ERemoteStoragePublishedFileVisibility vis) => vis switch
    {
        ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPublic => "public",
        ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityFriendsOnly => "friends",
        ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPrivate => "private",
        ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityUnlisted => "unlisted",
        _ => "unknown",
    };

    private static string UpdateStatusName(EItemUpdateStatus st) => st switch
    {
        EItemUpdateStatus.k_EItemUpdateStatusPreparingConfig => "正在准备配置",
        EItemUpdateStatus.k_EItemUpdateStatusPreparingContent => "正在准备内容",
        EItemUpdateStatus.k_EItemUpdateStatusUploadingContent => "正在上传内容",
        EItemUpdateStatus.k_EItemUpdateStatusUploadingPreviewFile => "正在上传预览图",
        EItemUpdateStatus.k_EItemUpdateStatusCommittingChanges => "正在提交更改",
        _ => "等待中",
    };

    public static string ItemUrl(ulong id) =>
        $"https://steamcommunity.com/sharedfiles/filedetails/?id={id}";

    public static string SteamItemUrl(ulong id) =>
        $"steam://url/CommunityFilePage/{id}";
}
