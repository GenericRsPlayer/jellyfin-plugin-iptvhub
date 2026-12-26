using System.Xml.Serialization;
using Jellyfin.Plugin.IptvHub.Channels;
using Jellyfin.Plugin.IptvHub.Configuration;
using Jellyfin.Plugin.IptvHub.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.IptvHub.Tests;

public class CategoryTreeTests
{
    [Fact]
    public void FlatCategoriesStayTopLevel()
    {
        var news = Cat("news", "News");
        var sports = Cat("sports", "Sports");
        var categories = new[] { news, sports };

        Assert.False(CategoryTree.Sanitize(categories));
        Assert.True(CategoryTree.IsTopLevel(news, CategoryTree.Index(categories)));
        Assert.True(CategoryTree.IsTopLevel(sports, CategoryTree.Index(categories)));
        Assert.Empty(CategoryTree.DescendantIds(news.Id, categories));
    }

    [Fact]
    public void SanitizeBreaksCyclesAndMissingParents()
    {
        var a = Cat("a", "A", "b");
        var b = Cat("b", "B", "a");
        var orphan = Cat("c", "C", "missing");
        var self = Cat("d", "D", "d");
        var categories = new[] { a, b, orphan, self };

        Assert.True(CategoryTree.Sanitize(categories));
        Assert.Equal(string.Empty, orphan.ParentId);
        Assert.Equal(string.Empty, self.ParentId);
        var byId = CategoryTree.Index(categories);
        Assert.False(CategoryTree.CreatesCycle(a.Id, a.ParentId, byId));
        Assert.False(CategoryTree.CreatesCycle(b.Id, b.ParentId, byId));
        Assert.True(CategoryTree.IsTopLevel(a, byId) || CategoryTree.IsTopLevel(b, byId));
    }

    [Fact]
    public void CycleCheckRejectsSelfAndDescendants()
    {
        var parent = Cat("p", "Parent");
        var child = Cat("c", "Child", "p");
        var grand = Cat("g", "Grand", "c");
        var byId = CategoryTree.Index(new[] { parent, child, grand });

        Assert.True(CategoryTree.CreatesCycle(parent.Id, parent.Id, byId));
        Assert.True(CategoryTree.CreatesCycle(parent.Id, child.Id, byId));
        Assert.True(CategoryTree.CreatesCycle(parent.Id, grand.Id, byId));
        Assert.False(CategoryTree.CreatesCycle(child.Id, parent.Id, byId));
        Assert.True(CategoryTree.IsDescendantOf(grand.Id, parent.Id, byId));
        Assert.False(CategoryTree.IsDescendantOf(parent.Id, grand.Id, byId));
    }

    [Fact]
    public void HiddenParentHidesSubtree()
    {
        var parent = Cat("p", "Parent");
        parent.Hidden = true;
        var child = Cat("c", "Child", "p");
        var grand = Cat("g", "Grand", "c");
        var byId = CategoryTree.Index(new[] { parent, child, grand });

        Assert.True(CategoryTree.IsEffectivelyHidden(parent, byId));
        Assert.True(CategoryTree.IsEffectivelyHidden(child, byId));
        Assert.True(CategoryTree.IsEffectivelyHidden(grand, byId));
    }

    [Fact]
    public void DeleteReparentsDirectChildrenToFormerParent()
    {
        var root = Cat("r", "Root");
        var parent = Cat("p", "Parent", "r");
        var child = Cat("c", "Child", "p");
        var other = Cat("o", "Other", "p");
        var categories = new List<CustomCategory> { root, parent, child, other };

        CategoryTree.ReparentChildren(categories, parent.Id, parent.ParentId);
        categories.Remove(parent);

        Assert.Equal("r", child.ParentId);
        Assert.Equal("r", other.ParentId);
        Assert.Equal(string.Empty, root.ParentId);
    }

    [Fact]
    public void InclusiveCountIncludesDescendantChannelsOnce()
    {
        var parent = Cat("p", "Parent");
        var child = Cat("c", "Child", "p");
        var channels = new[]
        {
            Channel("one", "c"),
            Channel("two", "p", "c")
        };

        Assert.Equal(2, CategoryTree.InclusiveChannelCount(parent.Id, channels, new[] { parent, child }));
        Assert.Equal(2, CategoryTree.InclusiveChannelCount(child.Id, channels, new[] { parent, child }));
    }

    [Fact]
    public void FlatXmlWithoutParentIdLoadsAsTopLevel()
    {
        const string xml = """
            <?xml version="1.0"?>
            <PluginConfiguration>
              <Categories>
                <CustomCategory>
                  <Id>news1</Id>
                  <Name>News</Name>
                  <SortOrder>0</SortOrder>
                </CustomCategory>
                <CustomCategory>
                  <Id>sports1</Id>
                  <Name>Sports</Name>
                  <SortOrder>1</SortOrder>
                </CustomCategory>
              </Categories>
            </PluginConfiguration>
            """;

        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var reader = new StringReader(xml);
        var cfg = Assert.IsType<PluginConfiguration>(serializer.Deserialize(reader));

        Assert.Equal(2, cfg.Categories.Length);
        Assert.All(cfg.Categories, c => Assert.Equal(string.Empty, c.ParentId));
        Assert.False(CategoryTree.Sanitize(cfg.Categories));
        Assert.Equal(new[] { "News", "Sports" }, cfg.Categories.Select(c => c.Name));
    }

    private static CustomCategory Cat(string id, string name, string parentId = "")
        => new() { Id = id, Name = name, ParentId = parentId };

    private static Models.IptvChannel Channel(string key, params string[] categoryIds)
        => new() { Key = key, Name = key, CategoryIds = categoryIds.ToList() };
}

[Collection("Plugin")]
public class NestedCategoryBrowseTests
{
    [Fact]
    public async Task RootListsOnlyTopLevelVisibleCategories()
    {
        using var harness = await Harness.CreateAsync();
        var top = await harness.Channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);

        Assert.Equal(new[] { "Local News", "Sports", "All Channels" }, top.Items.Select(i => i.Name));
        Assert.All(top.Items.Where(i => i.Name != "All Channels"), i => Assert.Equal(ChannelItemType.Folder, i.Type));
        Assert.Equal(top.Items.Select(i => i.Id).Distinct().Count(), top.Items.Count);
    }

    [Fact]
    public async Task OpeningParentShowsChildFoldersAndDirectChannels()
    {
        using var harness = await Harness.CreateAsync();
        var top = await harness.Channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);
        var news = top.Items.Single(i => i.Name == "Local News");
        var nested = await harness.Channel.GetChannelItems(new InternalChannelItemQuery { FolderId = news.Id }, CancellationToken.None);

        Assert.Equal(new[] { "Region A", "Region B", "News Desk" }, nested.Items.Select(i => i.Name));
        Assert.All(nested.Items, i => Assert.Equal(ChannelItemType.Folder, i.Type));
        Assert.All(nested.Items, i => Assert.Equal(ChannelFolderType.Container, i.FolderType));

        var regionA = await harness.Channel.GetChannelItems(new InternalChannelItemQuery { FolderId = nested.Items[0].Id }, CancellationToken.None);
        Assert.Equal(new[] { "News A1" }, regionA.Items.Select(BareName));
        Assert.All(regionA.Items, i => Assert.Equal(ChannelItemType.Media, i.Type));

        harness.Plugin.Configuration.Categories.Single(c => c.Name == "Local News").Groups = new[] { "Desk" };
        await harness.Manager.RefreshAsync(false, CancellationToken.None);
        var withDirect = await harness.Channel.GetChannelItems(new InternalChannelItemQuery { FolderId = news.Id }, CancellationToken.None);
        Assert.Equal(new[] { "Region A", "Region B", "News Desk" }, withDirect.Items.Take(3).Select(i => i.Name));
        Assert.Equal(ChannelItemType.Media, withDirect.Items[3].Type);
        Assert.Equal("News Desk", BareName(withDirect.Items[3]));
    }

    [Fact]
    public async Task EmptyContainerParentStaysVisibleWithDescendantCount()
    {
        using var harness = await Harness.CreateAsync();
        var parent = harness.Snapshot.CustomCategories.Single(c => c.Name == "Local News");

        Assert.Equal(0, parent.ChannelCount);
        Assert.Equal(3, parent.InclusiveChannelCount);
        Assert.False(parent.EffectivelyHidden);

        var top = await harness.Channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);
        var folder = top.Items.Single(i => i.Name == "Local News");
        Assert.Contains("3 channels", folder.Overview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiLevelNestingIsBrowsable()
    {
        using var harness = await Harness.CreateAsync(deep: true);
        var top = await harness.Channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);
        Assert.Equal(new[] { "Local News", "Sports", "All Channels" }, top.Items.Select(i => i.Name));

        var news = await harness.OpenAsync(top, "Local News");
        Assert.Equal(new[] { "North", "Region B", "News Desk" }, news.Items.Select(i => i.Name));
        Assert.All(news.Items, i => Assert.Equal(ChannelItemType.Folder, i.Type));

        var north = await harness.OpenAsync(news, "North");
        Assert.Equal(new[] { "Region A" }, north.Items.Select(i => i.Name));

        var regionA = await harness.OpenAsync(north, "Region A");
        Assert.Equal(new[] { "News A1" }, regionA.Items.Select(BareName));
    }

    [Fact]
    public async Task HiddenParentHidesSubtreeFromBrowsing()
    {
        using var harness = await Harness.CreateAsync();
        harness.Plugin.Configuration.Categories.Single(c => c.Name == "Local News").Hidden = true;
        await harness.Manager.RefreshAsync(false, CancellationToken.None);

        var top = await harness.Channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);
        Assert.Equal(new[] { "Sports", "All Channels" }, top.Items.Select(i => i.Name));

        var hiddenParent = harness.Snapshot.CustomCategories.Single(c => c.Name == "Local News");
        var hiddenChild = harness.Snapshot.CustomCategories.Single(c => c.Name == "Region A");
        Assert.True(hiddenParent.EffectivelyHidden);
        Assert.True(hiddenChild.EffectivelyHidden);

        var parentItems = await harness.Channel.GetChannelItems(new InternalChannelItemQuery { FolderId = "cat_" + hiddenParent.Id }, CancellationToken.None);
        var childItems = await harness.Channel.GetChannelItems(new InternalChannelItemQuery { FolderId = "cat_" + hiddenChild.Id }, CancellationToken.None);
        Assert.Empty(parentItems.Items);
        Assert.Empty(childItems.Items);
    }

    [Fact]
    public async Task RuntimeCycleIsBrokenAndCategoriesStayReachable()
    {
        using var harness = await Harness.CreateAsync();
        var a = harness.Plugin.Configuration.Categories.Single(c => c.Name == "Region A");
        var b = harness.Plugin.Configuration.Categories.Single(c => c.Name == "Region B");
        a.ParentId = b.Id;
        b.ParentId = a.Id;
        await harness.Manager.RefreshAsync(false, CancellationToken.None);

        var byId = CategoryTree.Index(harness.Plugin.Configuration.Categories);
        Assert.False(CategoryTree.CreatesCycle(a.Id, a.ParentId, byId));
        Assert.False(CategoryTree.CreatesCycle(b.Id, b.ParentId, byId));

        var top = await harness.Channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);
        var reachable = new HashSet<string>(top.Items.Select(i => i.Name), StringComparer.Ordinal);
        foreach (var folder in top.Items.Where(i => i.Type == ChannelItemType.Folder && i.Name != "All Channels"))
        {
            var nested = await harness.Channel.GetChannelItems(new InternalChannelItemQuery { FolderId = folder.Id }, CancellationToken.None);
            foreach (var item in nested.Items)
            {
                reachable.Add(item.Name);
            }
        }

        Assert.Contains("Region A", reachable);
        Assert.Contains("Region B", reachable);
    }

    [Fact]
    public async Task DeletingParentReparentsChildrenToTopLevel()
    {
        using var harness = await Harness.CreateAsync();
        var categories = harness.Plugin.Configuration.Categories.ToList();
        var parent = categories.Single(c => c.Name == "Local News");
        CategoryTree.ReparentChildren(categories, parent.Id, parent.ParentId);
        categories.Remove(parent);
        harness.Plugin.Configuration.Categories = categories.ToArray();
        await harness.Manager.RefreshAsync(false, CancellationToken.None);

        Assert.All(
            harness.Plugin.Configuration.Categories.Where(c => c.Name is "Region A" or "Region B" or "News Desk"),
            c => Assert.Equal(string.Empty, c.ParentId));

        var top = await harness.Channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);
        Assert.Equal(new[] { "Region A", "Region B", "News Desk", "Sports", "All Channels" }, top.Items.Select(i => i.Name));
    }

    [Fact]
    public async Task FlatConfigurationStillListsEveryCategoryAtRoot()
    {
        using var harness = await Harness.CreateAsync(nested: false);
        var top = await harness.Channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);

        Assert.Equal(new[] { "Region A", "Region B", "News Desk", "Sports", "All Channels" }, top.Items.Select(i => i.Name));
        var regionA = await harness.OpenAsync(top, "Region A");
        Assert.Equal(new[] { "News A1" }, regionA.Items.Select(BareName));
        Assert.All(regionA.Items, i => Assert.Equal(ChannelItemType.Media, i.Type));
    }

    [Fact]
    public async Task LiveTvPlaylistGroupingStaysFlat()
    {
        using var harness = await Harness.CreateAsync();
        var names = IptvManager.VisibleCategoryNames(harness.Plugin.Configuration);
        var playlist = IptvManager.WritePlaylist(null, harness.Snapshot.Channels.Where(c => !c.Hidden), names, false);

        Assert.Contains("group-title=\"Region A\"", playlist, StringComparison.Ordinal);
        Assert.Contains("group-title=\"Sports\"", playlist, StringComparison.Ordinal);
        Assert.DoesNotContain("group-title=\"Local News\"", playlist, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FolderIdsStayUniqueAcrossNestedLevels()
    {
        using var harness = await Harness.CreateAsync(deep: true);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await CollectFolderIdsAsync(harness.Channel, string.Empty, ids);

        Assert.Contains(ids, id => id.StartsWith("cat_", StringComparison.Ordinal));
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    private static async Task CollectFolderIdsAsync(IptvHubChannel channel, string folderId, HashSet<string> ids)
    {
        var result = await channel.GetChannelItems(
            new InternalChannelItemQuery { FolderId = folderId.Length == 0 ? null : folderId },
            CancellationToken.None);
        foreach (var item in result.Items.Where(i => i.Type == ChannelItemType.Folder))
        {
            Assert.True(ids.Add(item.Id), "Duplicate folder id: " + item.Id);
            await CollectFolderIdsAsync(channel, item.Id, ids);
        }
    }

    private static string BareName(ChannelItemInfo item)
    {
        var name = item.Name;
        var split = name.IndexOf("  ", StringComparison.Ordinal);
        return split >= 0 ? name[(split + 2)..] : name;
    }

    private sealed class Harness : IDisposable
    {
        private Harness(string root, Plugin plugin, IptvManager manager)
        {
            Root = root;
            Plugin = plugin;
            Manager = manager;
            Channel = new IptvHubChannel(manager);
        }

        public string Root { get; }

        public Plugin Plugin { get; }

        public IptvManager Manager { get; }

        public IptvHubChannel Channel { get; }

        public IptvSnapshot Snapshot => Manager.Snapshot;

        public static async Task<Harness> CreateAsync(bool nested = true, bool deep = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "iptvhub-nested-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var playlist = Path.Combine(root, "list.m3u");
            await File.WriteAllTextAsync(playlist, """
                #EXTM3U
                #EXTINF:-1 group-title="Region A",News A1
                http://example.test/a1
                #EXTINF:-1 group-title="Region B",News B1
                http://example.test/b1
                #EXTINF:-1 group-title="Desk",News Desk
                http://example.test/desk
                #EXTINF:-1 group-title="Sports",Match Day
                http://example.test/sports
                """);

            var paths = new Mock<IApplicationPaths>();
            paths.SetupGet(p => p.PluginsPath).Returns(Path.Combine(root, "plugins"));
            paths.SetupGet(p => p.PluginConfigurationsPath).Returns(Path.Combine(root, "plugincfg"));
            paths.SetupGet(p => p.CachePath).Returns(Path.Combine(root, "cache"));
            paths.SetupGet(p => p.DataPath).Returns(Path.Combine(root, "data"));
            var xml = new Mock<IXmlSerializer>();
            xml.Setup(x => x.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>())).Returns(new PluginConfiguration());
            xml.Setup(x => x.SerializeToFile(It.IsAny<object>(), It.IsAny<string>()));
            var plugin = new Plugin(paths.Object, xml.Object);
            Directory.CreateDirectory(plugin.DataFolderPath);

            var localNews = new CustomCategory { Id = "localnews", Name = "Local News", SortOrder = 0 };
            var north = new CustomCategory { Id = "north", Name = "North", ParentId = nested && deep ? localNews.Id : string.Empty, SortOrder = 1 };
            var regionA = new CustomCategory
            {
                Id = "regiona",
                Name = "Region A",
                ParentId = nested ? (deep ? north.Id : localNews.Id) : string.Empty,
                Groups = new[] { "Region A" },
                SortOrder = 2
            };
            var regionB = new CustomCategory
            {
                Id = "regionb",
                Name = "Region B",
                ParentId = nested ? localNews.Id : string.Empty,
                Groups = new[] { "Region B" },
                SortOrder = 3
            };
            var desk = new CustomCategory
            {
                Id = "desk",
                Name = "News Desk",
                ParentId = nested ? localNews.Id : string.Empty,
                Groups = new[] { "Desk" },
                SortOrder = 4
            };
            var sports = new CustomCategory { Id = "sports", Name = "Sports", Groups = new[] { "Sports" }, SortOrder = 5 };

            var cfg = plugin.Configuration;
            cfg.AutoCreateGroupCategories = false;
            cfg.ShowPlaylistGroups = false;
            cfg.ShowAllChannelsFolder = true;
            cfg.RegisterWithLiveTv = false;
            cfg.UsePlaylistGuideUrls = false;
            cfg.Playlists = new[] { new PlaylistSource { Name = "Test", Kind = SourceKind.File, Location = playlist } };
            cfg.Categories = deep && nested
                ? new[] { localNews, north, regionA, regionB, desk, sports }
                : nested
                    ? new[] { localNews, regionA, regionB, desk, sports }
                    : new[] { regionA, regionB, desk, sports };

            var liveTv = new LiveTvOptions { TunerHosts = Array.Empty<TunerHostInfo>(), ListingProviders = Array.Empty<ListingsProviderInfo>() };
            var config = new Mock<IConfigurationManager>();
            config.Setup(c => c.GetConfiguration("livetv")).Returns(() => liveTv);
            config.SetupGet(c => c.CommonApplicationPaths).Returns(paths.Object);
            var tuners = new Mock<ITunerHostManager>();
            var listings = new Mock<IListingsManager>();
            var tasks = new Mock<ITaskManager>();
            tasks.SetupGet(t => t.ScheduledTasks).Returns(Array.Empty<IScheduledTaskWorker>());
            var http = new Mock<IHttpClientFactory>();
            http.Setup(h => h.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());

            var publisher = new LiveTvPublisher(config.Object, tuners.Object, listings.Object, tasks.Object, NullLogger<LiveTvPublisher>.Instance);
            var manager = new IptvManager(new SourceFetcher(http.Object, NullLogger<SourceFetcher>.Instance), publisher, NullLogger<IptvManager>.Instance);
            var harness = new Harness(root, plugin, manager);
            var snap = await manager.RefreshAsync(true, CancellationToken.None);
            Assert.Empty(snap.Errors);
            Assert.Equal(4, snap.Channels.Count);
            return harness;
        }

        public async Task<ChannelItemResult> OpenAsync(ChannelItemResult parent, string name)
        {
            var folder = parent.Items.Single(i => i.Name == name);
            return await Channel.GetChannelItems(new InternalChannelItemQuery { FolderId = folder.Id }, CancellationToken.None);
        }

        public void Dispose()
        {
            Manager.Dispose();
            try
            {
                Directory.Delete(Root, true);
            }
            catch (IOException)
            {
            }
        }
    }
}

[CollectionDefinition("Plugin", DisableParallelization = true)]
public class PluginCollection
{
}
