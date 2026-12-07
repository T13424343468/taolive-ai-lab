using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>L0 仓储装配入口：一处建齐全部仓储与初始化器，上层经此取用。</summary>
public sealed class DataHub
{
    public Db Db { get; }
    public IChannelRepository Channels { get; }
    public IFeedRepository Feeds { get; }
    public ISourceRepository Sources { get; }
    public IChannelSourceRepository ChannelSources { get; }
    public ISourceStatsRepository SourceStats { get; }
    public IWatchStatsRepository WatchStats { get; }
    public IFavoriteRepository Favorites { get; }
    public IPlayHistoryRepository PlayHistory { get; }
    public ISettingRepository Settings { get; }
    public ISourceProbeQueueRepository ProbeQueue { get; }
    public IUserPrefRepository UserPrefs { get; }
    public IResourceRepository Resources { get; }
    public IEpgRepository Epg { get; }
    public IDatabaseInitializer Initializer { get; }

    public DataHub(string dbPath, string? seedFilePath = null)
    {
        Db = new Db(dbPath);
        Channels = new ChannelRepository(Db);
        Feeds = new FeedRepository(Db);
        Sources = new SourceRepository(Db);
        ChannelSources = new ChannelSourceRepository(Db);
        SourceStats = new SourceStatsRepository(Db);
        WatchStats = new WatchStatsRepository(Db);
        Favorites = new FavoriteRepository(Db);
        PlayHistory = new PlayHistoryRepository(Db);
        Settings = new SettingRepository(Db);
        ProbeQueue = new SourceProbeQueueRepository(Db);
        UserPrefs = new UserPrefRepository(Db);
        Resources = new ResourceRepository(Db);
        Epg = new EpgRepository(Db);
        Initializer = new DatabaseInitializer(Db, dbPath, seedFilePath);
    }
}
