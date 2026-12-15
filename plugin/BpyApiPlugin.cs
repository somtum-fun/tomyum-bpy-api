// bancho.py's v1 & read-only v2 API for TomYum — entry point: settings, routes, and the login-time hook.
//
// Serves every endpoint of bancho.py's app/api/v1/api.py (the somtum.fun fork) on api.<domain>/v1/...
// and osu.<domain>/bpy-api/v1/..., plus bancho.py's public read-only v2 endpoints (app/api/v2/*) on
// api.<domain>/v2/... and osu.<domain>/bpy-api/v2/..., from TomYum's and the website's databases.
// Needs only TomYum.Plugins.Abstractions, and Plugins:Trusted for the database. Human docs: README.md.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TomYum.Plugins.Abstractions;

namespace TomYum.Plugins.BpyApi;

/// <summary>An API handler.</summary>
internal delegate Task<PluginHttpResponse> Endpoint(Api api, PluginHttpRequest request, CancellationToken cancellationToken);

/// <summary>The plugin: bancho.py's v1 and read-only v2 APIs over TomYum.</summary>
public sealed class BpyApiPlugin : IPlugin
{
    public const string Id = "tomyum.bpy-api";

    private static readonly string[] HttpMethods = ["GET", "POST", "PUT", "PATCH", "DELETE"];
    private static readonly string[] V2CatchAllSuffixes = ["/{a}", "/{a}/{b}", "/{a}/{b}/{c}", "/{a}/{b}/{c}/{d}"];

    private readonly List<IDisposable> _registrations = new();

    public PluginManifest Manifest { get; } = new(
        Id: Id,
        Name: "bancho.py API (v1 & v2)",
        Version: "1.1.1",
        Authors: "Phapoom Saksri",
        Description: "bancho.py's public v1 and read-only v2 APIs on api.<domain>/{v1,v2} and osu.<domain>/bpy-api/{v1,v2}, over TomYum's data.");

    internal Api? Api { get; private set; }

    /// <summary>bancho.py's public v1 routes: method, name (the path after /v1/), handler.</summary>
    internal static IReadOnlyList<(string Method, string Name, Endpoint Handler)> Routes { get; } = BuildRoutes();

    /// <summary>bancho.py's public read-only v2 routes: method, pattern (the path after /v2/), handler.</summary>
    internal static IReadOnlyList<(string Method, string Pattern, Endpoint Handler)> V2Routes { get; } = BuildV2Routes();

    private static List<(string Method, string Name, Endpoint Handler)> BuildRoutes() =>
    [
        ("GET", "search_players", Players.SearchAsync),
        ("GET", "get_player_count", Players.CountAsync),
        ("GET", "get_player_info", Players.InfoAsync),
        ("GET", "special_players", Players.SpecialAsync),
        ("GET", "get_recent_scores", Scores.RecentAsync),
        ("GET", "get_recent_players", Players.RecentAsync),
        ("GET", "get_top_osu_std_scores", Scores.TopStdAsync),
        ("GET", "get_player_status", Players.StatusAsync),
        ("GET", "get_player_scores", Scores.PlayerAsync),
        ("GET", "get_player_achievements", Players.AchievementsAsync),
        ("GET", "get_player_most_played", Players.MostPlayedAsync),
        ("GET", "get_map_info", Maps.InfoAsync),
        ("GET", "get_beatmapset_info", Maps.SetInfoAsync),
        ("GET", "get_map_scores", Scores.MapAsync),
        ("GET", "get_score_info", Scores.InfoAsync),
        ("GET", "get_replay", Scores.ReplayAsync),
        ("GET", "get_leaderboard", Leaderboards.PlayersAsync),
        ("GET", "statistics", Players.StatisticsAsync),
        ("GET", "get_all_users", Players.AllUsersAsync),
        ("GET", "get_top_play", Scores.TopPlayAsync),
        ("GET", "get_clan", Leaderboards.ClanAsync),
        ("GET", "get_clans_leaderboard", Leaderboards.ClansAsync),
        ("GET", "search_beatmaps", Maps.SearchAsync),
        ("GET", "get_total_scores", Scores.TotalAsync),
        ("GET", "get_rank_one_history", RankHistory.RankOneAsync),
    ];

    private static List<(string Method, string Pattern, Endpoint Handler)> BuildV2Routes() =>
    [
        ("GET", "server/stats", V2.ServerStatsAsync),
        ("GET", "clans", V2.ClansAsync),
        ("GET", "clans/{clan_id}", V2.ClanAsync),
        ("GET", "maps", V2.MapsAsync),
        ("GET", "maps/{map_id}", V2.MapAsync),
        ("GET", "maps/{map_id}/rating", V2.MapRatingAsync),
        ("GET", "maps/{map_id}/scores", V2.MapScoresAsync),
        ("GET", "scores", V2.ScoresAsync),
        ("GET", "scores/{score_id}", V2.ScoreAsync),
        ("GET", "scores/{score_id}/replay", V2.ScoreReplayAsync),
        ("GET", "players", V2.PlayersAsync),
        // Literal /players/search must be registered before /players/{player_id_or_name}.
        ("GET", "players/search", V2.PlayersSearchAsync),
        ("GET", "players/{player_id_or_name}", V2.PlayerAsync),
        ("GET", "players/{player_id}/status", V2.PlayerStatusAsync),
        ("GET", "players/{player_id}/stats", V2.PlayerStatsAsync),
        ("GET", "players/{player_id}/stats/{mode}", V2.PlayerModeStatsAsync),
        ("GET", "players/{player_id}/scores", V2.PlayerScoresAsync),
        ("GET", "players/{player_id}/most_played", V2.PlayerMostPlayedAsync),
        ("GET", "players/{player_id}/favourites", V2.PlayerFavouritesAsync),
        ("GET", "leaderboards/{mode}", V2.LeaderboardAsync),
    ];

    /// <summary>Where the v1 API is served: (subdomain or null for any host, path prefix).</summary>
    internal static List<(string? Subdomain, string Prefix)> Mounts(ApiOptions options) =>
        BuildMounts(options, options?.ApiPrefix ?? string.Empty, options?.WebsitePrefix ?? string.Empty);

    /// <summary>Where the v2 API is served: (subdomain or null for any host, path prefix).</summary>
    internal static List<(string? Subdomain, string Prefix)> V2Mounts(ApiOptions options) =>
        BuildMounts(options, options?.ApiV2Prefix ?? string.Empty, options?.WebsiteV2Prefix ?? string.Empty);

    private static List<(string? Subdomain, string Prefix)> BuildMounts(ApiOptions options, string apiPrefix, string websitePrefix)
    {
        ArgumentNullException.ThrowIfNull(options);
        var mounts = new List<(string? Subdomain, string Prefix)>();
        void Add(string subdomain, string prefix)
        {
            prefix = (prefix ?? string.Empty).Trim().TrimEnd('/');
            if (prefix.Length == 0)
                return;
            if (!prefix.StartsWith('/'))
                prefix = "/" + prefix;
            var host = string.IsNullOrWhiteSpace(subdomain) ? null : subdomain.Trim();
            if (!mounts.Contains((host, prefix)))
                mounts.Add((host, prefix));
        }

        Add(options.ApiSubdomain, apiPrefix);
        Add(options.WebsiteSubdomain, websitePrefix);
        return mounts;
    }

    internal static ApiOptions ReadOptions(IPluginConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var defaults = new ApiOptions();
        return new ApiOptions
        {
            OsuWebDatabase = config.Get("osuWebDatabase", defaults.OsuWebDatabase) ?? defaults.OsuWebDatabase,
            TomyumDatabase = config.Get("tomyumDatabase", defaults.TomyumDatabase) ?? defaults.TomyumDatabase,
            ModeScoreIdOffset = config.Get("modeScoreIdOffset", defaults.ModeScoreIdOffset),
            Domain = config.Get("domain", defaults.Domain) ?? string.Empty,
            ReplaysPath = config.Get("replaysPath", defaults.ReplaysPath) ?? string.Empty,
            LazerReplaysPath = config.Get("lazerReplaysPath", defaults.LazerReplaysPath) ?? string.Empty,
            Version = config.Get("version", defaults.Version) ?? defaults.Version,
            ApiSubdomain = config.Get("apiSubdomain", defaults.ApiSubdomain) ?? string.Empty,
            ApiPrefix = config.Get("apiPrefix", defaults.ApiPrefix) ?? string.Empty,
            ApiV2Prefix = config.Get("apiV2Prefix", defaults.ApiV2Prefix) ?? string.Empty,
            WebsiteSubdomain = config.Get("websiteSubdomain", defaults.WebsiteSubdomain) ?? string.Empty,
            WebsitePrefix = config.Get("websitePrefix", defaults.WebsitePrefix) ?? string.Empty,
            WebsiteV2Prefix = config.Get("websiteV2Prefix", defaults.WebsiteV2Prefix) ?? string.Empty,
            SearchLimit = Math.Clamp(config.Get("searchLimit", defaults.SearchLimit), 1, 100_000),
            InactiveDays = Math.Clamp(config.Get("inactiveDays", defaults.InactiveDays), 0, 36500),
        };
    }

    public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var logger = context.Logger;
        var options = ReadOptions(context.Config);
        var api = new Api(
            context.Data, options, context.GetHostService<IHostPlayerView>(), context.GetHostService<IHostOnlineCounts>(), logger);
        Api = api;

        if (!api.HasDatabase)
        {
            logger.Warn($"{Id}: no database access, so only the endpoints that need none answer. Add \"{Id}\" to Plugins:Trusted.");
        }
        else
        {
            await ProbeSchemaAsync(api, logger, cancellationToken).ConfigureAwait(false);
        }

        _registrations.Add(context.Events.Subscribe<PlayerLoginEvent>((e, _) =>
        {
            api.LoginTimes[e.UserId] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            return Task.CompletedTask;
        }));

        var mounts = Mounts(options);
        foreach (var (subdomain, prefix) in mounts)
        {
            foreach (var (method, name, handler) in Routes)
                _registrations.Add(context.Http.Map(method, $"{prefix}/{name}", (request, ct) => RunAsync(api, handler, request, ct, v2: false), subdomain: subdomain));

            // Anything else under the prefix: FastAPI's 404, or 405 for a known path with another method.
            foreach (var method in HttpMethods)
            {
                _registrations.Add(context.Http.Map(
                    method,
                    prefix + "/{path}",
                    (request, _) => Task.FromResult(Fallback(request)),
                    subdomain: subdomain));
            }
        }

        var v2Mounts = V2Mounts(options);
        foreach (var (subdomain, prefix) in v2Mounts)
        {
            var capturedPrefix = prefix;
            foreach (var (method, pattern, handler) in V2Routes)
                _registrations.Add(context.Http.Map(method, $"{capturedPrefix}/{pattern}", (request, ct) => RunAsync(api, handler, request, ct, v2: true), subdomain: subdomain));

            // Multi-segment fallback under the v2 prefix: 405 for known read-only routes, 404 for omitted write/session paths.
            foreach (var suffix in V2CatchAllSuffixes)
            {
                foreach (var method in HttpMethods)
                {
                    _registrations.Add(context.Http.Map(
                        method,
                        capturedPrefix + suffix,
                        (request, _) => Task.FromResult(V2Fallback(capturedPrefix, request)),
                        subdomain: subdomain));
                }
            }
        }

        var allMounts = mounts.Concat(v2Mounts).Select(m => (m.Subdomain is null ? "*" : m.Subdomain + ".<domain>") + m.Prefix);
        logger.Info($"{Id}: bancho.py's API on " + string.Join(", ", allMounts));
    }

    public Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        foreach (var registration in _registrations)
            registration.Dispose();
        _registrations.Clear();
        return Task.CompletedTask;
    }

    internal static PluginHttpResponse Fallback(PluginHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.RouteValues.TryGetValue("path", out var name);
        return Routes.Any(r => r.Name == name) ? Respond.MethodNotAllowed() : Respond.NotFound();
    }

    internal static PluginHttpResponse V2Fallback(string prefix, PluginHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = request.Path ?? string.Empty;
        var relative = path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)
            ? path[(prefix.Length + 1)..]
            : string.Empty;
        var segments = relative.Split('/', StringSplitOptions.None);
        return V2Routes.Any(r => MatchesSegments(r.Pattern, segments))
            ? Respond.MethodNotAllowed()
            : Respond.NotFound();
    }

    private static bool MatchesSegments(string pattern, string[] segments)
    {
        var template = pattern.Split('/');
        if (template.Length != segments.Length)
            return false;
        for (var i = 0; i < template.Length; i++)
        {
            var part = template[i];
            var isParam = part.Length >= 2 && part[0] == '{' && part[^1] == '}';
            if (isParam)
            {
                if (segments[i].Length == 0)
                    return false;
            }
            else if (!string.Equals(part, segments[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal static async Task<PluginHttpResponse> RunAsync(Api api, Endpoint handler, PluginHttpRequest request, CancellationToken cancellationToken, bool v2 = false)
    {
        try
        {
            return await handler(api, request, cancellationToken).ConfigureAwait(false);
        }
        catch (NoDatabaseException ex)
        {
            return v2 ? Respond.V2Failure(503, ex.Message) : Respond.Status(503, ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // one failed request answers 500 like FastAPI; the error goes to the log
        catch (Exception ex)
#pragma warning restore CA1031
        {
            api.Logger?.Error($"{Id}: {request.Method} {request.Path} failed", ex);
            return Respond.InternalError();
        }
    }

    /// <summary>Optional website tables: TomYum's account flags (the anti-cheat whitelist) may not exist on every install.</summary>
    private static async Task ProbeSchemaAsync(Api api, IPluginLogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var count = await api.Db.ScalarAsync(
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @db AND table_name = 'tomyum_account_flags'",
                new Dictionary<string, object?> { ["@db"] = api.Options.OsuWebDatabase },
                cancellationToken).ConfigureAwait(false);
            api.Sql.HasAccountFlags = count > 0;
        }
#pragma warning disable CA1031 // the database may be down at startup; the default (flags present) stays
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.Warn($"{Id}: couldn't look at the website's tables yet ({ex.Message}); assuming TomYum's account flags are there.");
        }
    }
}
