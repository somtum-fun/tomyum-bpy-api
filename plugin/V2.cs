// bancho.py's public read-only v2 API (app/api/v2/{server,clans,maps,scores,players,leaderboards}.py).
//
// Write, session, account-creation and private-relationship endpoints are intentionally omitted so the
// plugin remains 100% read-only and exposes only public player, clan, beatmap, score and ranking data.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TomYum.Plugins.Abstractions;

namespace TomYum.Plugins.BpyApi;

internal static class V2
{
    private const int CountCacheSeconds = 30;

    private static readonly ConcurrentDictionary<string, (DateTimeOffset Until, long Value)> CountCache = new(StringComparer.Ordinal);

    private static async Task<long> CachedCountAsync(string key, Func<Task<long>> factory)
    {
        var now = DateTimeOffset.UtcNow;
        if (CountCache.TryGetValue(key, out var cached) && cached.Until > now)
            return cached.Value;

        var value = await factory().ConfigureAwait(false);
        if (CountCache.Count > 512)
            CountCache.Clear();
        CountCache[key] = (now.AddSeconds(CountCacheSeconds), value);
        return value;
    }

    private static JObj PageMeta(long total, long page, long pageSize) => new()
    {
        { "total", total },
        { "page", page },
        { "page_size", pageSize },
    };

    // -------------------------------------------------------------------------
    // Server
    // -------------------------------------------------------------------------

    /// <summary>GET /v2/server/stats: online and total registered players.</summary>
    public static async Task<PluginHttpResponse> ServerStatsAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var online = await api.OnlineCountAsync(cancellationToken).ConfigureAwait(false);
        var total = await CachedCountAsync("server:total_players", () =>
            api.Db.ScalarAsync($"SELECT COUNT(*) FROM {api.Sql.O}.phpbb_users u WHERE u.user_type <> 1", null, cancellationToken))
            .ConfigureAwait(false);

        return Respond.V2Success(new JObj
        {
            { "online_players", online },
            { "total_players", total },
        });
    }

    // -------------------------------------------------------------------------
    // Clans (osu-web teams)
    // -------------------------------------------------------------------------

    private static JObj ClanJson(Row row) => new()
    {
        { "id", row.Long("id") },
        { "name", row.Text("name") },
        { "tag", row.Text("tag") },
        { "owner", row.Long("owner") },
        { "created_at", row.Time("created_at") ?? DateTime.UnixEpoch },
    };

    /// <summary>GET /v2/clans: paginated list of clans (teams), with meta.total.</summary>
    public static async Task<PluginHttpResponse> ClansAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var page = args.Int("page", 1, ge: 1) ?? 1;
        var pageSize = args.Int("page_size", 50, ge: 1, le: 100) ?? 50;
        if (args.HasErrors)
            return args.ErrorResponse();

        var o = api.Sql.O;
        var total = await CachedCountAsync("clans:all", () =>
            api.Db.ScalarAsync($"SELECT COUNT(*) FROM {o}.teams", null, cancellationToken)).ConfigureAwait(false);

        var offset = (page - 1) * pageSize;
        if (offset > ApiOptions.MaxOffset)
            return Respond.V2Success(new List<object?>(), PageMeta(total, page, pageSize));

        var rows = await api.Db.QueryAsync(
            $"SELECT CAST(t.id AS SIGNED) AS id, t.name AS name, t.short_name AS tag, CAST(t.leader_id AS SIGNED) AS owner, t.created_at AS created_at"
            + $" FROM {o}.teams t ORDER BY t.id ASC LIMIT @limit OFFSET @offset",
            new Dictionary<string, object?> { ["@limit"] = pageSize, ["@offset"] = offset },
            cancellationToken).ConfigureAwait(false);

        return Respond.V2Success(rows.Select(r => (object?)ClanJson(r)).ToList(), PageMeta(total, page, pageSize));
    }

    /// <summary>GET /v2/clans/{clan_id}: one clan by id.</summary>
    public static async Task<PluginHttpResponse> ClanAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var clanId = args.PathInt(request.RouteValues, "clan_id");
        if (args.HasErrors)
            return args.ErrorResponse();

        var row = await api.Db.FirstAsync(
            $"SELECT CAST(t.id AS SIGNED) AS id, t.name AS name, t.short_name AS tag, CAST(t.leader_id AS SIGNED) AS owner, t.created_at AS created_at"
            + $" FROM {api.Sql.O}.teams t WHERE t.id = @id",
            new Dictionary<string, object?> { ["@id"] = clanId },
            cancellationToken).ConfigureAwait(false);
        if (row is null)
            return Respond.V2Failure(404, "Clan not found.");

        return Respond.V2Success(ClanJson(row));
    }

    // -------------------------------------------------------------------------
    // Maps
    // -------------------------------------------------------------------------

    private static string V2MapColumns =>
        Sql.BeatmapColumns + ", COALESCE(b.filename, '') AS filename, COALESCE(tb.StatusFrozen, 0) AS frozen";

    private static JObj MapJson(Row row)
    {
        var setId = row.Long("set_id");
        return new JObj
        {
            { "id", row.Long("id") },
            { "server", setId >= Maps.CustomIdFloor ? "priv" : "osu!" },
            { "set_id", setId },
            { "status", row.Long("status") },
            { "md5", row.Text("md5") },
            { "artist", row.Text("artist") },
            { "title", row.Text("title") },
            { "version", row.Text("version") },
            { "creator", row.Text("creator") },
            { "filename", row.Text("filename") },
            { "last_update", row.Time("last_update") ?? DateTime.UnixEpoch },
            { "total_length", row.Long("total_length") },
            { "max_combo", row.Long("max_combo") },
            { "frozen", row.Bool("frozen") },
            { "plays", row.Long("plays") },
            { "passes", row.Long("passes") },
            { "mode", row.Long("mode") },
            { "bpm", row.Double("bpm") },
            { "cs", row.Double("cs") },
            { "ar", row.Double("ar") },
            { "od", row.Double("od") },
            { "hp", row.Double("hp") },
            { "diff", row.Double("diff") },
        };
    }

    private static JObj ScoreBeatmapJson(Row row) => new()
    {
        { "id", row.Long("id") },
        { "set_id", row.Long("set_id") },
        { "md5", row.Text("md5") },
        { "status", row.Long("status") },
        { "artist", row.Text("artist") },
        { "title", row.Text("title") },
        { "version", row.Text("version") },
        { "creator", row.Text("creator") },
        { "last_update", row.Time("last_update") ?? DateTime.UnixEpoch },
        { "total_length", row.Long("total_length") },
        { "max_combo", row.Long("max_combo") },
        { "plays", row.Long("plays") },
        { "passes", row.Long("passes") },
        { "mode", row.Long("mode") },
        { "bpm", row.Double("bpm") },
        { "cs", row.Double("cs") },
        { "ar", row.Double("ar") },
        { "od", row.Double("od") },
        { "hp", row.Double("hp") },
        { "diff", row.Double("diff") },
    };

    /// <summary>GET /v2/maps: paginated beatmaps with optional filters and meta.total.</summary>
    public static async Task<PluginHttpResponse> MapsAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var setId = args.Int("set_id");
        var server = args.Str("server");
        var status = args.Int("status");
        var artist = args.Str("artist");
        var creator = args.Str("creator");
        var filename = args.Str("filename");
        var mode = args.Int("mode");
        var frozen = args.BoolOrNull("frozen");
        var page = args.Int("page", 1, ge: 1) ?? 1;
        var pageSize = args.Int("page_size", 50, ge: 1, le: 100) ?? 50;
        if (args.HasErrors)
            return args.ErrorResponse();

        var sql = api.Sql;
        var parameters = new Dictionary<string, object?>();
        var where = new List<string> { "b.deleted_at IS NULL" };
        var needsSet = false;
        var needsTomyum = false;

        if (setId is { } sid)
        {
            where.Add("b.beatmapset_id = @set_id");
            parameters["@set_id"] = sid;
        }

        if (server is not null)
        {
            if (string.Equals(server, "osu!", StringComparison.Ordinal))
                where.Add($"b.beatmapset_id < {Maps.CustomIdFloor.ToString(CultureInfo.InvariantCulture)}");
            else if (string.Equals(server, "priv", StringComparison.Ordinal))
                where.Add($"b.beatmapset_id >= {Maps.CustomIdFloor.ToString(CultureInfo.InvariantCulture)}");
            else
                return Respond.V2Success(new List<object?>(), PageMeta(0, page, pageSize));
        }

        if (status is { } st)
        {
            needsTomyum = true;
            where.Add($"{RankedStatus.Sql("tb", "b")} = @status");
            parameters["@status"] = st;
        }

        if (artist is not null)
        {
            needsSet = true;
            where.Add("bs.artist = @artist");
            parameters["@artist"] = artist;
        }

        if (creator is not null)
        {
            needsSet = true;
            where.Add("bs.creator = @creator");
            parameters["@creator"] = creator;
        }

        if (filename is not null)
        {
            where.Add("b.filename = @filename");
            parameters["@filename"] = filename;
        }

        if (mode is { } m)
        {
            where.Add("b.playmode = @mode");
            parameters["@mode"] = m;
        }

        if (frozen is { } fr)
        {
            needsTomyum = true;
            where.Add("COALESCE(tb.StatusFrozen, 0) = @frozen");
            parameters["@frozen"] = fr ? 1 : 0;
        }

        var filterFrom = $"{sql.O}.osu_beatmaps b"
            + (needsSet ? $" JOIN {sql.O}.osu_beatmapsets bs ON bs.beatmapset_id = b.beatmapset_id" : string.Empty)
            + (needsTomyum ? $" LEFT JOIN {sql.T}.beatmaps tb ON tb.Id = b.beatmap_id" : string.Empty);
        var whereSql = string.Join(" AND ", where);
        var cacheKey = $"maps:{setId}:{server}:{status}:{artist}:{creator}:{filename}:{mode}:{frozen}";
        var total = await CachedCountAsync(cacheKey, () =>
            api.Db.ScalarAsync($"SELECT COUNT(*) FROM {filterFrom} WHERE {whereSql}", parameters, cancellationToken))
            .ConfigureAwait(false);

        var offset = (page - 1) * pageSize;
        if (offset > ApiOptions.MaxOffset || total == 0)
            return Respond.V2Success(new List<object?>(), PageMeta(total, page, pageSize));

        var idParams = new Dictionary<string, object?>(parameters) { ["@limit"] = pageSize, ["@offset"] = offset };
        var idRows = await api.Db.QueryAsync(
            $"SELECT CAST(b.beatmap_id AS SIGNED) AS id FROM {filterFrom} WHERE {whereSql} ORDER BY b.beatmap_id ASC LIMIT @limit OFFSET @offset",
            idParams,
            cancellationToken).ConfigureAwait(false);
        if (idRows.Count == 0)
            return Respond.V2Success(new List<object?>(), PageMeta(total, page, pageSize));

        var fetchParams = new Dictionary<string, object?>();
        var inList = Db.InList(fetchParams, "m", idRows.Select(r => r.Long("id")));
        var rows = await api.Db.QueryAsync(
            $"SELECT {V2MapColumns} FROM {sql.BeatmapFrom} WHERE b.beatmap_id IN ({inList}) ORDER BY b.beatmap_id ASC",
            fetchParams,
            cancellationToken).ConfigureAwait(false);

        return Respond.V2Success(rows.Select(r => (object?)MapJson(r)).ToList(), PageMeta(total, page, pageSize));
    }

    /// <summary>GET /v2/maps/{map_id}: one beatmap by id.</summary>
    public static async Task<PluginHttpResponse> MapAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var mapId = args.PathInt(request.RouteValues, "map_id");
        if (args.HasErrors)
            return args.ErrorResponse();

        var row = await api.Db.FirstAsync(
            $"SELECT {V2MapColumns} FROM {api.Sql.BeatmapFrom} WHERE b.beatmap_id = @id AND b.deleted_at IS NULL LIMIT 1",
            new Dictionary<string, object?> { ["@id"] = mapId },
            cancellationToken).ConfigureAwait(false);
        if (row is null)
            return Respond.V2Failure(404, "Map not found.");

        return Respond.V2Success(MapJson(row));
    }

    /// <summary>GET /v2/maps/{map_id}/rating: average player rating and vote count for the beatmap's set.</summary>
    public static async Task<PluginHttpResponse> MapRatingAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var mapId = args.PathInt(request.RouteValues, "map_id");
        if (args.HasErrors)
            return args.ErrorResponse();

        var map = await Maps.FindRowAsync(api, mapId, null, cancellationToken).ConfigureAwait(false);
        if (map is null)
            return Respond.V2Failure(404, "Map not found.");

        var o = api.Sql.O;
        var rating = await api.Db.FirstAsync(
            $"SELECT AVG(r.rating) AS average, CAST(COUNT(*) AS SIGNED) AS count"
            + $" FROM {o}.osu_user_beatmapset_ratings r JOIN {o}.phpbb_users u ON u.user_id = r.user_id AND {Sql.Visible("u")}"
            + " WHERE r.beatmapset_id = @set",
            new Dictionary<string, object?> { ["@set"] = map.Long("set_id") },
            cancellationToken).ConfigureAwait(false);

        var count = rating?.Long("count") ?? 0;
        return Respond.V2Success(new JObj
        {
            { "average", count > 0 && rating is not null && !rating.IsNull("average") ? rating.Double("average") : null },
            { "count", count },
        });
    }

    /// <summary>GET /v2/maps/{map_id}/scores: a map's leaderboard or recent scores.</summary>
    public static async Task<PluginHttpResponse> MapScoresAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var mapId = args.PathInt(request.RouteValues, "map_id");
        var scope = args.Literal("scope", "best", "best", "recent");
        var mode = args.GameMode("mode", 0);
        var limit = args.Int("limit", 50, ge: 1, le: 100) ?? 50;
        if (args.HasErrors)
            return args.ErrorResponse();

        var map = await Maps.FindRowAsync(api, mapId, null, cancellationToken).ConfigureAwait(false);
        if (map is null)
            return Respond.V2Failure(404, "Map not found.");

        var sql = api.Sql;
        var parameters = new Dictionary<string, object?> { ["@mode"] = mode, ["@limit"] = limit };
        string where;
        if (GameModes.IsVanilla(mode))
        {
            parameters["@map"] = map.Long("id");
            where = "sc.beatmap_id = @map";
        }
        else
        {
            parameters["@md5"] = map.Text("md5");
            where = "sc.map_md5 = @md5";
        }

        where += " AND sc.mode = @mode AND sc.status = 2";
        var orderBy = scope == "best"
            ? (GameModes.IsVanilla(mode) ? "sc.sort_score DESC, sc.id" : "sc.pp DESC, sc.id")
            : "sc.play_time DESC, sc.id DESC";

        var rows = await api.Db.QueryAsync(
            $"SELECT sc.*, u.username AS player_name, {Sql.Country("u")} AS country,"
            + " CAST(c.id AS SIGNED) AS clan_id, c.name AS clan_name, c.short_name AS clan_tag"
            + $" FROM ({sql.ScoresFor(mode)}) sc"
            + $" JOIN {sql.O}.phpbb_users u ON u.user_id = sc.userid AND {Sql.Visible("u")}"
            + $" LEFT JOIN {sql.O}.team_members cm ON cm.user_id = u.user_id"
            + $" LEFT JOIN {sql.O}.teams c ON c.id = cm.team_id"
            + $" WHERE {where} ORDER BY {orderBy} LIMIT @limit",
            parameters,
            cancellationToken).ConfigureAwait(false);

        var data = rows.Select(r => (object?)MapScoreJson(r)).ToList();
        return Respond.V2Success(data, new JObj
        {
            { "total", data.Count },
            { "scope", scope },
            { "mode", mode },
        });
    }

    // -------------------------------------------------------------------------
    // Scores
    // -------------------------------------------------------------------------

    private static JObj ScorePlayerJson(Row row)
    {
        var clanId = row.LongOrNull("clan_id");
        return new JObj
        {
            { "id", row.Long("userid") },
            { "name", row.Text("player_name") },
            { "country", row.Text("country") },
            { "clan_id", clanId is > 0 ? clanId : null },
            { "clan_name", clanId is > 0 ? row.Str("clan_name") : null },
            { "clan_tag", clanId is > 0 ? row.Str("clan_tag") : null },
        };
    }

    private static JObj ScoreJson(Row row, bool includeUserId = true)
    {
        var obj = new JObj
        {
            { "id", row.Long("id") },
            { "map_md5", row.Text("map_md5") },
        };
        if (includeUserId)
            obj.Add("userid", row.Long("userid"));
        obj.Add("score", row.Long("score"));
        obj.Add("pp", row.Double("pp"));
        obj.Add("acc", row.Double("acc"));
        obj.Add("max_combo", row.Long("max_combo"));
        obj.Add("mods", row.Long("mods"));
        obj.Add("n300", row.Long("n300"));
        obj.Add("n100", row.Long("n100"));
        obj.Add("n50", row.Long("n50"));
        obj.Add("nmiss", row.Long("nmiss"));
        obj.Add("ngeki", row.Long("ngeki"));
        obj.Add("nkatu", row.Long("nkatu"));
        obj.Add("grade", row.Text("grade"));
        obj.Add("status", row.Long("status"));
        obj.Add("mode", row.Long("mode"));
        obj.Add("play_time", row.Time("play_time") ?? DateTime.UnixEpoch);
        obj.Add("time_elapsed", row.Long("time_elapsed"));
        obj.Add("perfect", row.Bool("perfect"));
        return obj;
    }

    private static JObj MapScoreJson(Row row)
    {
        var score = ScoreJson(row, includeUserId: false);
        score.Add("player", ScorePlayerJson(row));
        return score;
    }

    private static JObj PlayerScoreJson(Row row, JObj? beatmap)
    {
        var score = ScoreJson(row, includeUserId: false);
        score.Add("beatmap", beatmap);
        return score;
    }

    /// <summary>GET /v2/scores: paginated scores across vanilla and Relax/Autopilot, with fast cached meta.total.</summary>
    public static async Task<PluginHttpResponse> ScoresAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var mapMd5 = args.Str("map_md5");
        var mods = args.Int("mods");
        var status = args.Int("status");
        var mode = args.Int("mode");
        var userId = args.Int("user_id");
        var page = args.Int("page", 1, ge: 1) ?? 1;
        var pageSize = args.Int("page_size", 50, ge: 1, le: 100) ?? 50;
        if (args.HasErrors)
            return args.ErrorResponse();

        if (mode is { } requestedMode && (requestedMode < 0 || requestedMode > 8 || GameModes.IsUnused(requestedMode)))
            return Respond.V2Success(new List<object?>(), PageMeta(0, page, pageSize));

        var includeVanilla = mode is null || GameModes.IsVanilla(mode.Value);
        var includeMode = mode is null || !GameModes.IsVanilla(mode.Value);
        var offset = (page - 1) * pageSize;
        var cacheKey = $"scores:{mapMd5}:{mods}:{status}:{mode}:{userId}";

        if (mods is null && status is null)
            return await FastScoresAsync(api, mapMd5, mode, userId, includeVanilla, includeMode, page, pageSize, offset, cacheKey, cancellationToken).ConfigureAwait(false);

        return await FilteredScoresAsync(api, mapMd5, mods, status, mode, userId, includeVanilla, includeMode, page, pageSize, offset, cacheKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fast path when neither <c>mods</c> nor <c>status</c> is filtered (covers <c>GET /v2/scores</c> as
    /// osu-server-list.com polls it, plus mode/user/map filters): counts directly on the base tables without
    /// running the per-row <c>BetterPlay</c> lateral join or <c>LazerMods</c> JSON scan, then materialises
    /// full score columns only for the &lt;= 100 ids on the requested page.
    /// </summary>
    private static async Task<PluginHttpResponse> FastScoresAsync(
        Api api, string? mapMd5, long? mode, long? userId, bool includeVanilla, bool includeMode,
        long page, long pageSize, long offset, string cacheKey, CancellationToken cancellationToken)
    {
        var sql = api.Sql;
        var parameters = new Dictionary<string, object?>();
        var vanillaWhere = new List<string>
        {
            "(s.preserve = 1 OR s.passed = 0)",
            "(t.Id IS NULL OR (t.HeldAt IS NULL AND NOT t.OffBoard))",
            $"NOT EXISTS (SELECT 1 FROM {sql.O}.tomyum_held_scores hs WHERE hs.score_id = s.id AND hs.status = 'held')",
            $"NOT {Sql.RelaxPlay("s")}",
        };
        var modeWhere = new List<string> { "t.Mode >= 4", "t.HeldAt IS NULL", "NOT t.OffBoard" };

        if (mode is { } m)
        {
            parameters["@mode"] = m;
            vanillaWhere.Add("s.ruleset_id = @mode");
            modeWhere.Add("t.Mode = @mode");
        }

        if (userId is { } uid)
        {
            parameters["@user"] = uid;
            vanillaWhere.Add("s.user_id = @user");
            modeWhere.Add("t.UserId = @user");
        }

        if (mapMd5 is not null)
        {
            parameters["@md5"] = mapMd5;
            vanillaWhere.Add("b.checksum = @md5");
            modeWhere.Add("t.BeatmapMd5 = @md5");
        }

        var vanillaFrom = $" FROM {sql.O}.scores s"
            + $" JOIN {sql.O}.phpbb_users u ON u.user_id = s.user_id AND {Sql.Visible("u")}"
            + $" JOIN {sql.O}.osu_beatmaps b ON b.beatmap_id = s.beatmap_id AND b.deleted_at IS NULL"
            + $" LEFT JOIN {sql.T}.scores t ON t.Id = s.legacy_score_id"
            + " WHERE " + string.Join(" AND ", vanillaWhere);

        var modeFrom = $" FROM {sql.T}.scores t"
            + $" JOIN {sql.O}.phpbb_users u ON u.user_id = t.UserId AND {Sql.Visible("u")}"
            + $" JOIN {sql.O}.osu_beatmaps b ON b.beatmap_id = t.BeatmapId AND b.deleted_at IS NULL"
            + " WHERE " + string.Join(" AND ", modeWhere);

        var total = await CachedCountAsync(cacheKey, async () =>
        {
            var countParts = new List<string>();
            if (includeVanilla)
                countParts.Add($"(SELECT COUNT(*){vanillaFrom})");
            if (includeMode)
                countParts.Add($"(SELECT COUNT(*){modeFrom})");
            return countParts.Count == 0
                ? 0
                : await api.Db.ScalarAsync("SELECT " + string.Join(" + ", countParts), parameters, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (offset > ApiOptions.MaxOffset || total == 0)
            return Respond.V2Success(new List<object?>(), PageMeta(total, page, pageSize));

        var take = (offset + pageSize).ToString(CultureInfo.InvariantCulture);
        var idBranches = new List<string>();
        if (includeVanilla)
            idBranches.Add($"(SELECT CAST(0 AS SIGNED) AS is_mode, CAST(s.id AS SIGNED) AS raw_id, CAST(s.id AS SIGNED) AS id, s.ended_at AS play_time{vanillaFrom} ORDER BY s.id DESC LIMIT {take})");
        if (includeMode)
            idBranches.Add($"(SELECT CAST(1 AS SIGNED) AS is_mode, CAST(t.Id AS SIGNED) AS raw_id, CAST({sql.ModeScoreIdOffset.ToString(CultureInfo.InvariantCulture)} + t.Id AS SIGNED) AS id, t.SubmittedAt AS play_time{modeFrom} ORDER BY t.Id DESC LIMIT {take})");

        var pageParams = new Dictionary<string, object?>(parameters) { ["@offset"] = offset, ["@limit"] = pageSize };
        var idRows = await api.Db.QueryAsync(
            string.Join(" UNION ALL ", idBranches) + " ORDER BY play_time DESC, id DESC LIMIT @offset, @limit",
            pageParams,
            cancellationToken).ConfigureAwait(false);
        if (idRows.Count == 0)
            return Respond.V2Success(new List<object?>(), PageMeta(total, page, pageSize));

        var vanillaIds = idRows.Where(r => r.Long("is_mode") == 0).Select(r => r.Long("raw_id")).ToList();
        var modeIds = idRows.Where(r => r.Long("is_mode") == 1).Select(r => r.Long("raw_id")).ToList();
        var byPublicId = new Dictionary<long, JObj>();

        if (vanillaIds.Count > 0)
        {
            var vp = new Dictionary<string, object?>();
            var vRows = await api.Db.QueryAsync(
                $"SELECT sc.* FROM ({sql.VanillaScores}) sc WHERE sc.raw_id IN ({Db.InList(vp, "v", vanillaIds)})",
                vp,
                cancellationToken).ConfigureAwait(false);
            foreach (var r in vRows)
                byPublicId[r.Long("id")] = ScoreJson(r);
        }

        if (modeIds.Count > 0)
        {
            var mp = new Dictionary<string, object?>();
            var mRows = await api.Db.QueryAsync(
                $"SELECT sc.* FROM ({sql.ModeScores}) sc WHERE sc.raw_id IN ({Db.InList(mp, "m", modeIds)})",
                mp,
                cancellationToken).ConfigureAwait(false);
            foreach (var r in mRows)
                byPublicId[r.Long("id")] = ScoreJson(r);
        }

        var ordered = new List<object?>();
        foreach (var idRow in idRows)
        {
            if (byPublicId.TryGetValue(idRow.Long("id"), out var score))
                ordered.Add(score);
        }

        return Respond.V2Success(ordered, PageMeta(total, page, pageSize));
    }

    private static async Task<PluginHttpResponse> FilteredScoresAsync(
        Api api, string? mapMd5, long? mods, long? status, long? mode, long? userId, bool includeVanilla, bool includeMode,
        long page, long pageSize, long offset, string cacheKey, CancellationToken cancellationToken)
    {
        var sql = api.Sql;
        var parameters = new Dictionary<string, object?>();
        var where = new List<string> { "1 = 1" };
        if (mapMd5 is not null)
        {
            where.Add("sc.map_md5 = @md5");
            parameters["@md5"] = mapMd5;
        }

        if (mods is { } md)
        {
            where.Add("sc.mods = @mods");
            parameters["@mods"] = md;
        }

        if (status is { } st)
        {
            where.Add("sc.status = @status");
            parameters["@status"] = st;
        }

        if (mode is { } m)
        {
            where.Add("sc.mode = @mode");
            parameters["@mode"] = m;
        }

        if (userId is { } uid)
        {
            where.Add("sc.userid = @user");
            parameters["@user"] = uid;
        }

        var whereSql = string.Join(" AND ", where);
        string BranchFrom(string source) =>
            $" FROM ({source}) sc JOIN {sql.O}.phpbb_users u ON u.user_id = sc.userid AND {Sql.Visible("u")} WHERE {whereSql}";

        var total = await CachedCountAsync(cacheKey, async () =>
        {
            var parts = new List<string>();
            if (includeVanilla)
                parts.Add($"(SELECT COUNT(*){BranchFrom(sql.VanillaScores)})");
            if (includeMode)
                parts.Add($"(SELECT COUNT(*){BranchFrom(sql.ModeScores)})");
            return parts.Count == 0
                ? 0
                : await api.Db.ScalarAsync("SELECT " + string.Join(" + ", parts), parameters, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (offset > ApiOptions.MaxOffset || total == 0)
            return Respond.V2Success(new List<object?>(), PageMeta(total, page, pageSize));

        var take = (offset + pageSize).ToString(CultureInfo.InvariantCulture);
        var branches = new List<string>();
        if (includeVanilla)
            branches.Add($"(SELECT sc.*{BranchFrom(sql.VanillaScores)} ORDER BY sc.play_time DESC, sc.id DESC LIMIT {take})");
        if (includeMode)
            branches.Add($"(SELECT sc.*{BranchFrom(sql.ModeScores)} ORDER BY sc.play_time DESC, sc.id DESC LIMIT {take})");

        var pageParams = new Dictionary<string, object?>(parameters) { ["@offset"] = offset, ["@limit"] = pageSize };
        var rows = await api.Db.QueryAsync(
            string.Join(" UNION ALL ", branches) + " ORDER BY play_time DESC, id DESC LIMIT @offset, @limit",
            pageParams,
            cancellationToken).ConfigureAwait(false);

        return Respond.V2Success(rows.Select(r => (object?)ScoreJson(r)).ToList(), PageMeta(total, page, pageSize));
    }

    /// <summary>GET /v2/scores/{score_id}: one score with embedded beatmap and player.</summary>
    public static async Task<PluginHttpResponse> ScoreAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var scoreId = args.PathInt(request.RouteValues, "score_id");
        if (args.HasErrors)
            return args.ErrorResponse();

        var sql = api.Sql;
        var row = await Scores.FindAsync(
            api, scoreId, cancellationToken,
            ", CAST(c.id AS SIGNED) AS clan_id, c.name AS clan_name, c.short_name AS clan_tag",
            $" LEFT JOIN {sql.O}.team_members cm ON cm.user_id = u.user_id LEFT JOIN {sql.O}.teams c ON c.id = cm.team_id")
            .ConfigureAwait(false);
        if (row is null)
            return Respond.V2Failure(404, "Score not found.");

        var mapRow = await Maps.FindRowAsync(api, row.Long("beatmap_id"), null, cancellationToken).ConfigureAwait(false);
        if (mapRow is null)
            return Respond.V2Failure(404, "Score not found.");

        var detail = ScoreJson(row);
        detail.Add("beatmap", ScoreBeatmapJson(mapRow));
        detail.Add("player", ScorePlayerJson(row));
        return Respond.V2Success(detail);
    }

    /// <summary>GET /v2/scores/{score_id}/replay: download the full .osr replay.</summary>
    public static async Task<PluginHttpResponse> ScoreReplayAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var scoreId = args.PathInt(request.RouteValues, "score_id");
        if (args.HasErrors)
            return args.ErrorResponse();

        var row = await Scores.FindAsync(
            api, scoreId, cancellationToken,
            ", bs.artist AS artist, bs.title AS title, b.version AS version",
            $" JOIN {api.Sql.O}.osu_beatmaps b ON b.beatmap_id = sc.beatmap_id JOIN {api.Sql.O}.osu_beatmapsets bs ON bs.beatmapset_id = b.beatmapset_id")
            .ConfigureAwait(false);
        var path = row is null ? null : api.ReplayPath(row.Text("replay_source"), row.Long("replay_key"));
        if (row is null || path is null || !File.Exists(path))
            return Respond.V2Failure(404, "Replay not found.");

        var file = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var complete = row.Text("replay_source") == "lazer";
        var playedAt = row.Time("play_time") ?? DateTime.UtcNow;
        var username = row.Text("player_name");
        var body = complete
            ? file
            : Osr.Build(
                new ReplayHeader(
                    GameModes.Vanilla(row.Long("mode")), row.Text("map_md5"), username,
                    row.Int("n300"), row.Int("n100"), row.Int("n50"), row.Int("ngeki"), row.Int("nkatu"), row.Int("nmiss"),
                    row.Int("score"), row.Int("max_combo"), row.Bool("perfect"), row.Int("mods"), playedAt, scoreId),
                file);

        var filename = Osr.FileName(username, row.Text("artist"), row.Text("title"), row.Text("version"), playedAt);
        var asciiBuilder = new StringBuilder(filename.Length);
        foreach (var ch in filename)
            asciiBuilder.Append(ch <= 0x7f && ch != '"' && ch != '\\' ? ch : '?');

        var headers = new Dictionary<string, string>
        {
            ["Content-Disposition"] = $"attachment; filename=\"{asciiBuilder}\"; filename*=UTF-8''{Osr.Quote(filename)}",
        };
        return Respond.Bytes(body, "application/x-osu-replay", headers);
    }

    // -------------------------------------------------------------------------
    // Players (strictly visible public accounts & public fields only)
    // -------------------------------------------------------------------------

    private static string PlayerSelectSql(Sql sql)
    {
        var o = sql.O;
        return $"SELECT CAST(u.user_id AS SIGNED) AS id, u.username AS name, {sql.Priv("u")} AS priv, {Sql.Country("u")} AS country,"
            + " CAST(u.user_regdate AS SIGNED) AS creation_time, CAST(u.user_lastvisit AS SIGNED) AS latest_activity,"
            + " u.osu_subscriber AS supporter, u.osu_subscriptionexpiry AS supporter_until,"
            + " CAST(u.osu_playmode AS SIGNED) AS preferred_mode, CAST(u.osu_playstyle AS SIGNED) AS play_style,"
            + " CAST(tm.team_id AS SIGNED) AS clan_id, CAST(tt.leader_id AS SIGNED) AS clan_leader_id,"
            + " up.post_text AS userpage, up.bbcode_uid AS userpage_uid,"
            + $" (SELECT IF(h.period = 0, 0, UNIX_TIMESTAMP(h.`timestamp`) + h.period) FROM {o}.osu_user_banhistory h"
            + " WHERE h.user_id = u.user_id AND h.ban_status IN (1, 2) ORDER BY h.`timestamp` DESC, h.ban_id DESC LIMIT 1) AS silence_end"
            + $" FROM {o}.phpbb_users u"
            + $" LEFT JOIN {o}.team_members tm ON tm.user_id = u.user_id"
            + $" LEFT JOIN {o}.teams tt ON tt.id = tm.team_id"
            + $" LEFT JOIN {o}.phpbb_posts up ON up.post_id = u.userpage_post_id";
    }

    private static JObj PlayerJson(Row row, long now)
    {
        var silenceEnd = row.Long("silence_end");
        var donorEnd = row.Bool("supporter") && row.Time("supporter_until") is { } until
            ? new DateTimeOffset(until).ToUnixTimeSeconds()
            : 0;
        var clanId = row.LongOrNull("clan_id") ?? 0;
        var userpage = row.Str("userpage");
        if (userpage is not null && row.Str("userpage_uid") is { Length: > 0 } uid)
            userpage = userpage.Replace(":" + uid, string.Empty, StringComparison.Ordinal);
        var name = row.Text("name");

        return new JObj
        {
            { "id", row.Long("id") },
            { "name", name },
            { "safe_name", Players.SafeName(name) },
            { "priv", row.Long("priv") },
            { "country", row.Text("country") },
            { "silence_end", silenceEnd > now ? silenceEnd : 0 },
            { "donor_end", donorEnd },
            { "creation_time", row.Long("creation_time") },
            { "latest_activity", row.Long("latest_activity") },
            { "clan_id", clanId },
            { "clan_priv", clanId == 0 ? 0 : row.Long("clan_leader_id") == row.Long("id") ? 3 : 1 },
            { "preferred_mode", row.Long("preferred_mode") },
            { "play_style", row.Long("play_style") },
            { "custom_badge_name", null },
            { "custom_badge_icon", null },
            { "userpage_content", string.IsNullOrEmpty(userpage) ? null : userpage },
        };
    }

    private static JObj V2StatsJson(JObj stat)
    {
        var rank = Convert.ToInt64(stat["rank"], CultureInfo.InvariantCulture);
        var countryRank = Convert.ToInt64(stat["country_rank"], CultureInfo.InvariantCulture);
        return new JObj
        {
            { "id", stat["id"] },
            { "mode", stat["mode"] },
            { "tscore", stat["tscore"] },
            { "rscore", stat["rscore"] },
            { "pp", Convert.ToDouble(stat["pp"], CultureInfo.InvariantCulture) },
            { "plays", stat["plays"] },
            { "playtime", stat["playtime"] },
            { "acc", stat["acc"] },
            { "max_combo", stat["max_combo"] },
            { "total_hits", stat["total_hits"] },
            { "replay_views", stat["replay_views"] },
            { "xh_count", stat["xh_count"] },
            { "x_count", stat["x_count"] },
            { "sh_count", stat["sh_count"] },
            { "s_count", stat["s_count"] },
            { "a_count", stat["a_count"] },
            { "rank", rank > 0 ? rank : null },
            { "country_rank", countryRank > 0 ? countryRank : null },
        };
    }

    /// <summary>GET /v2/players: paginated public player profiles.</summary>
    public static async Task<PluginHttpResponse> PlayersAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var priv = args.Int("priv");
        var country = args.Str("country");
        var clanId = args.Int("clan_id");
        var clanPriv = args.Int("clan_priv");
        var preferredMode = args.Int("preferred_mode");
        var playStyle = args.Int("play_style");
        var page = args.Int("page", 1, ge: 1) ?? 1;
        var pageSize = args.Int("page_size", 50, ge: 1, le: 100) ?? 50;
        if (args.HasErrors)
            return args.ErrorResponse();

        var sql = api.Sql;
        var o = sql.O;
        var parameters = new Dictionary<string, object?>();
        var where = new List<string> { Sql.Visible("u"), $"NOT {sql.IsBot("u.user_id")}" };
        var needsClan = clanId is not null || clanPriv is not null;

        if (priv is { } wantedPriv)
        {
            if (wantedPriv <= 0 || (wantedPriv & ~0x3ffffL) != 0)
            {
                where.Add($"{sql.Priv("u")} = @priv");
            }
            else
            {
                where.Add($"({sql.Priv("u")} & @priv) = @priv");
            }

            parameters["@priv"] = wantedPriv;
        }

        if (country is not null)
        {
            where.Add("u.country_acronym = @country");
            parameters["@country"] = country.ToUpperInvariant();
        }

        if (clanId is { } cid)
        {
            where.Add("COALESCE(tm.team_id, 0) = @clan_id");
            parameters["@clan_id"] = cid;
        }

        if (clanPriv is { } cpriv)
        {
            where.Add("(CASE WHEN tm.team_id IS NULL THEN 0 WHEN tt.leader_id = u.user_id THEN 3 ELSE 1 END) = @clan_priv");
            parameters["@clan_priv"] = cpriv;
        }

        if (preferredMode is { } pm)
        {
            where.Add("u.osu_playmode = @preferred_mode");
            parameters["@preferred_mode"] = pm;
        }

        if (playStyle is { } ps)
        {
            where.Add("u.osu_playstyle = @play_style");
            parameters["@play_style"] = ps;
        }

        var filterFrom = $"{o}.phpbb_users u"
            + (needsClan ? $" LEFT JOIN {o}.team_members tm ON tm.user_id = u.user_id LEFT JOIN {o}.teams tt ON tt.id = tm.team_id" : string.Empty);
        var whereSql = string.Join(" AND ", where);
        var cacheKey = $"players:{priv}:{country}:{clanId}:{clanPriv}:{preferredMode}:{playStyle}";
        var total = await CachedCountAsync(cacheKey, () =>
            api.Db.ScalarAsync($"SELECT COUNT(*) FROM {filterFrom} WHERE {whereSql}", parameters, cancellationToken))
            .ConfigureAwait(false);

        var offset = (page - 1) * pageSize;
        if (offset > ApiOptions.MaxOffset || total == 0)
            return Respond.V2Success(new List<object?>(), PageMeta(total, page, pageSize));

        var idParams = new Dictionary<string, object?>(parameters) { ["@limit"] = pageSize, ["@offset"] = offset };
        var idRows = await api.Db.QueryAsync(
            $"SELECT CAST(u.user_id AS SIGNED) AS id FROM {filterFrom} WHERE {whereSql} ORDER BY u.user_id ASC LIMIT @limit OFFSET @offset",
            idParams,
            cancellationToken).ConfigureAwait(false);
        if (idRows.Count == 0)
            return Respond.V2Success(new List<object?>(), PageMeta(total, page, pageSize));

        var fetchParams = new Dictionary<string, object?>();
        var inList = Db.InList(fetchParams, "u", idRows.Select(r => r.Long("id")));
        var rows = await api.Db.QueryAsync(
            $"{PlayerSelectSql(sql)} WHERE u.user_id IN ({inList}) ORDER BY u.user_id ASC",
            fetchParams,
            cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Respond.V2Success(rows.Select(r => (object?)PlayerJson(r, now)).ToList(), PageMeta(total, page, pageSize));
    }

    /// <summary>GET /v2/players/search: search visible players by username substring.</summary>
    public static async Task<PluginHttpResponse> PlayersSearchAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var q = args.RequiredStr("q", minLength: 2, maxLength: 32);
        if (args.HasErrors)
            return args.ErrorResponse();

        var escaped = q.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        var rows = await api.Db.QueryAsync(
            $"SELECT CAST(u.user_id AS SIGNED) AS id, u.username AS name FROM {api.Sql.O}.phpbb_users u"
            + $" WHERE u.username LIKE @name AND {Sql.Visible("u")}"
            + $" ORDER BY u.user_id ASC LIMIT {api.Options.SearchLimit.ToString(CultureInfo.InvariantCulture)}",
            new Dictionary<string, object?> { ["@name"] = "%" + escaped + "%" },
            cancellationToken).ConfigureAwait(false);

        var data = rows.Select(r => (object?)r.Pick("id", "name")).ToList();
        return Respond.V2Success(data, new JObj { { "total", data.Count } });
    }

    /// <summary>GET /v2/players/{player_id_or_name}: one public player profile by id or username.</summary>
    public static async Task<PluginHttpResponse> PlayerAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        string? key = null;
        if (args.Has("key"))
            key = args.Literal("key", "id", "id", "username");
        if (args.HasErrors)
            return args.ErrorResponse();

        request.RouteValues.TryGetValue("player_id_or_name", out var raw);
        var identifier = Uri.UnescapeDataString(raw ?? string.Empty);
        if (identifier.Length == 0)
            return Respond.V2Failure(404, "Player not found.");

        var isDigits = identifier.All(char.IsAsciiDigit);
        var asId = key == "username" ? false : key == "id" || isDigits;

        Row? found;
        if (asId)
        {
            if (!isDigits || !long.TryParse(identifier, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) || parsedId <= 0)
                return Respond.V2Failure(404, "Player not found.");
            found = await Players.FindAsync(api, parsedId, null, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            found = await Players.FindAsync(api, null, identifier, cancellationToken).ConfigureAwait(false);
        }

        if (found is null)
            return Respond.V2Failure(404, "Player not found.");

        var row = await api.Db.FirstAsync(
            $"{PlayerSelectSql(api.Sql)} WHERE u.user_id = @id AND {Sql.Visible("u")} LIMIT 1",
            new Dictionary<string, object?> { ["@id"] = found.Long("id") },
            cancellationToken).ConfigureAwait(false);
        if (row is null)
            return Respond.V2Failure(404, "Player not found.");

        return Respond.V2Success(PlayerJson(row, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    /// <summary>GET /v2/players/{player_id}/status: live presence for an online player, or 404 when offline.</summary>
    public static async Task<PluginHttpResponse> PlayerStatusAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var playerId = args.PathInt(request.RouteValues, "player_id");
        if (args.HasErrors)
            return args.ErrorResponse();

        var user = playerId > 0 ? await Players.FindAsync(api, playerId, null, cancellationToken).ConfigureAwait(false) : null;
        var online = user is null ? null : api.Players?.FindByUserId(user.Long("id"));
        if (user is null || online is null)
            return Respond.V2Failure(404, "Player status not found.");

        var loginTime = api.LoginTimes.TryGetValue(online.UserId, out var at)
            ? (long)at
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var beatmapId = online.BeatmapId;
        if (beatmapId <= 0 && !string.IsNullOrEmpty(online.BeatmapMd5))
        {
            var map = await Maps.FindRowAsync(api, null, online.BeatmapMd5, cancellationToken).ConfigureAwait(false);
            beatmapId = (int)(map?.Long("id") ?? 0);
        }

        return Respond.V2Success(new JObj
        {
            { "login_time", loginTime },
            { "action", (int)online.Action },
            { "info_text", online.ActionInfo },
            { "mode", online.GameMode },
            { "mods", (long)online.Mods },
            { "beatmap_id", beatmapId },
        });
    }

    /// <summary>GET /v2/players/{player_id}/stats: a player's stats across all modes.</summary>
    public static async Task<PluginHttpResponse> PlayerStatsAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var playerId = args.PathInt(request.RouteValues, "player_id");
        var page = args.Int("page", 1, ge: 1) ?? 1;
        var pageSize = args.Int("page_size", 50, ge: 1, le: 100) ?? 50;
        if (args.HasErrors)
            return args.ErrorResponse();

        var user = playerId > 0 ? await Players.FindAsync(api, playerId, null, cancellationToken).ConfigureAwait(false) : null;
        if (user is null)
            return Respond.V2Failure(404, "Player not found.");

        var stats = await Stats.ForPlayerAsync(api, user.Long("id"), cancellationToken).ConfigureAwait(false);
        var offset = (int)Math.Min((page - 1) * pageSize, int.MaxValue);
        var slice = stats.Skip(offset).Take((int)pageSize).Select(s => (object?)V2StatsJson(s)).ToList();
        return Respond.V2Success(slice, PageMeta(stats.Count, page, pageSize));
    }

    /// <summary>GET /v2/players/{player_id}/stats/{mode}: a player's stats in one mode.</summary>
    public static async Task<PluginHttpResponse> PlayerModeStatsAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var playerId = args.PathInt(request.RouteValues, "player_id");
        var mode = args.PathInt(request.RouteValues, "mode");
        if (args.HasErrors)
            return args.ErrorResponse();

        var user = playerId > 0 ? await Players.FindAsync(api, playerId, null, cancellationToken).ConfigureAwait(false) : null;
        if (user is null)
            return Respond.V2Failure(404, "Player not found.");

        if (mode < 0 || mode > 8 || Array.IndexOf(GameModes.Stats, (int)mode) < 0)
            return Respond.V2Failure(404, "Player stats not found.");

        var stats = await Stats.ForPlayerAsync(api, user.Long("id"), cancellationToken).ConfigureAwait(false);
        var match = stats.FirstOrDefault(s => Convert.ToInt64(s["mode"], CultureInfo.InvariantCulture) == mode);
        if (match is null)
            return Respond.V2Failure(404, "Player stats not found.");

        return Respond.V2Success(V2StatsJson(match));
    }

    /// <summary>GET /v2/players/{player_id}/scores: a player's best or recent scores with embedded beatmaps.</summary>
    public static async Task<PluginHttpResponse> PlayerScoresAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var playerId = args.PathInt(request.RouteValues, "player_id");
        var scope = args.Literal("scope", "best", "best", "recent");
        var mode = args.GameMode("mode", 0);
        var limit = args.Int("limit", 25, ge: 1, le: 100) ?? 25;
        var includeLoved = args.Bool("include_loved", false);
        var includeFailed = args.Bool("include_failed", true);
        if (args.HasErrors)
            return args.ErrorResponse();

        var user = playerId > 0 ? await Players.FindAsync(api, playerId, null, cancellationToken).ConfigureAwait(false) : null;
        if (user is null)
            return Respond.V2Failure(404, "Player not found.");

        var sql = api.Sql;
        var where = "sc.userid = @user AND sc.mode = @mode";
        string orderBy;
        if (scope == "best")
        {
            where += includeLoved ? " AND sc.status = 2 AND sc.map_status IN (2, 3, 5)" : " AND sc.status = 2 AND sc.map_status IN (2, 3)";
            orderBy = "sc.pp DESC, sc.id";
        }
        else
        {
            if (!includeFailed)
                where += " AND sc.status <> 0";
            orderBy = "sc.play_time DESC, sc.id DESC";
        }

        var rows = await api.Db.QueryAsync(
            $"SELECT sc.* FROM ({sql.ScoresFor(mode)}) sc"
            + $" JOIN {sql.O}.phpbb_users u ON u.user_id = sc.userid AND {Sql.Visible("u")}"
            + $" WHERE {where} ORDER BY {orderBy} LIMIT @limit",
            new Dictionary<string, object?> { ["@user"] = user.Long("id"), ["@mode"] = mode, ["@limit"] = limit },
            cancellationToken).ConfigureAwait(false);

        var beatmapIds = rows.Select(r => r.Long("beatmap_id")).Distinct().ToList();
        var beatmaps = new Dictionary<long, JObj>();
        if (beatmapIds.Count > 0)
        {
            var mp = new Dictionary<string, object?>();
            var mapRows = await api.Db.QueryAsync(
                $"SELECT {Sql.BeatmapColumns} FROM {sql.BeatmapFrom} WHERE b.beatmap_id IN ({Db.InList(mp, "b", beatmapIds)})",
                mp,
                cancellationToken).ConfigureAwait(false);
            foreach (var mr in mapRows)
                beatmaps[mr.Long("id")] = ScoreBeatmapJson(mr);
        }

        var data = rows.Select(r =>
        {
            beatmaps.TryGetValue(r.Long("beatmap_id"), out var bmap);
            return (object?)PlayerScoreJson(r, bmap);
        }).ToList();

        return Respond.V2Success(data, new JObj
        {
            { "total", data.Count },
            { "scope", scope },
            { "mode", mode },
        });
    }

    /// <summary>GET /v2/players/{player_id}/most_played: a player's most-played beatmaps in one mode.</summary>
    public static async Task<PluginHttpResponse> PlayerMostPlayedAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var playerId = args.PathInt(request.RouteValues, "player_id");
        var mode = args.GameMode("mode", 0);
        var limit = args.Int("limit", 25, ge: 1, le: 100) ?? 25;
        if (args.HasErrors)
            return args.ErrorResponse();

        var user = playerId > 0 ? await Players.FindAsync(api, playerId, null, cancellationToken).ConfigureAwait(false) : null;
        if (user is null)
            return Respond.V2Failure(404, "Player not found.");

        var sql = api.Sql;
        var plays = GameModes.IsVanilla(mode)
            ? $"SELECT s.beatmap_id AS beatmap_id, COUNT(*) AS plays FROM {sql.O}.scores s"
              + $" WHERE s.user_id = @user AND s.ruleset_id = @mode AND NOT {Sql.RelaxPlay("s")} GROUP BY s.beatmap_id"
            : $"SELECT t.BeatmapId AS beatmap_id, COUNT(*) AS plays FROM {sql.T}.scores t"
              + " WHERE t.UserId = @user AND t.Mode = @mode AND t.HeldAt IS NULL AND NOT t.OffBoard GROUP BY t.BeatmapId";

        var rows = await api.Db.QueryAsync(
            "SELECT CAST(b.beatmap_id AS SIGNED) AS id, CAST(b.beatmapset_id AS SIGNED) AS set_id, b.checksum AS md5,"
            + $" CAST({RankedStatus.Sql("tb", "b")} AS SIGNED) AS status, bs.artist AS artist, bs.title AS title,"
            + " b.version AS version, bs.creator AS creator, CAST(p.plays AS SIGNED) AS plays"
            + $" FROM ({plays}) p JOIN {sql.BeatmapFrom} ON b.beatmap_id = p.beatmap_id"
            + " ORDER BY p.plays DESC, b.beatmap_id LIMIT @limit",
            new Dictionary<string, object?> { ["@user"] = user.Long("id"), ["@mode"] = mode, ["@limit"] = limit },
            cancellationToken).ConfigureAwait(false);

        var data = rows.Select(r => (object?)r.Pick("id", "set_id", "md5", "status", "artist", "title", "version", "creator", "plays")).ToList();
        return Respond.V2Success(data, new JObj
        {
            { "total", data.Count },
            { "mode", mode },
        });
    }

    /// <summary>GET /v2/players/{player_id}/favourites: a player's favourite beatmapset ids.</summary>
    public static async Task<PluginHttpResponse> PlayerFavouritesAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var playerId = args.PathInt(request.RouteValues, "player_id");
        if (args.HasErrors)
            return args.ErrorResponse();

        var user = playerId > 0 ? await Players.FindAsync(api, playerId, null, cancellationToken).ConfigureAwait(false) : null;
        if (user is null)
            return Respond.V2Failure(404, "Player not found.");

        var rows = await api.Db.QueryAsync(
            $"SELECT CAST(f.beatmapset_id AS SIGNED) AS set_id FROM {api.Sql.O}.osu_favouritemaps f"
            + " WHERE f.user_id = @id ORDER BY f.dateadded DESC, f.beatmapset_id DESC",
            new Dictionary<string, object?> { ["@id"] = user.Long("id") },
            cancellationToken).ConfigureAwait(false);

        var setIds = rows.Select(r => (object?)r.Long("set_id")).ToList();
        return Respond.V2Success(setIds, new JObj { { "total", setIds.Count } });
    }

    // -------------------------------------------------------------------------
    // Leaderboards
    // -------------------------------------------------------------------------

    /// <summary>GET /v2/leaderboards/{mode}: global or country player ranking for a mode.</summary>
    public static async Task<PluginHttpResponse> LeaderboardAsync(Api api, PluginHttpRequest request, CancellationToken cancellationToken)
    {
        var args = new QueryArgs(request.Query);
        var mode = args.PathGameMode(request.RouteValues, "mode");
        var sort = args.Literal("sort", "pp", "pp", "rscore", "tscore", "acc", "plays", "playtime");
        var country = args.Str("country", minLength: 2, maxLength: 2);
        var page = args.Int("page", 1, ge: 1) ?? 1;
        var pageSize = args.Int("page_size", 50, ge: 1, le: 100) ?? 50;
        if (args.HasErrors)
            return args.ErrorResponse();

        var meta = new JObj { { "page", page }, { "page_size", pageSize } };
        var offset = (page - 1) * pageSize;
        if (offset > ApiOptions.MaxOffset)
            return Respond.V2Success(new List<object?>(), meta);

        var sql = api.Sql;
        var parameters = new Dictionary<string, object?> { ["@offset"] = offset, ["@limit"] = pageSize };
        string from;
        string columns;
        string order;
        if (GameModes.IsVanilla(mode))
        {
            var column = "s." + Stats.VanillaColumns[sort];
            from = $" FROM {Stats.VanillaTable(sql, mode)} s JOIN {sql.O}.phpbb_users u ON u.user_id = s.user_id AND {Sql.Visible("u")}"
                + $" WHERE {column} > 0{sql.VanillaActive("s")}";
            columns = Stats.VanillaColumnsSql(sql, mode, withRanks: false);
            order = $"{column} DESC, u.user_id";
        }
        else
        {
            var column = Stats.ModeSortSql(sql, sort);
            from = $" FROM {sql.T}.user_stats us JOIN {sql.O}.phpbb_users u ON u.user_id = us.UserId AND {Sql.Visible("u")}"
                + $" WHERE us.Mode = @mode AND {column} > 0{sql.ModeActive("us")}";
            parameters["@mode"] = mode;
            columns = Stats.ModeColumnsSql(sql, withRanks: false);
            order = $"{column} DESC, u.user_id";
        }

        if (country is not null)
        {
            from += " AND u.country_acronym = @country";
            parameters["@country"] = country.ToUpperInvariant();
        }

        var rows = await api.Db.QueryAsync(
            $"SELECT * FROM (SELECT CAST(u.user_id AS SIGNED) AS player_id, u.username AS name, {Sql.Country("u")} AS country, {columns},"
            + $" CAST((SELECT cm.team_id FROM {sql.O}.team_members cm WHERE cm.user_id = u.user_id) AS SIGNED) AS clan_id"
            + from
            + $" ORDER BY {order} LIMIT @offset, @limit) p"
            + $" LEFT JOIN (SELECT id AS team_id, name AS clan_name, short_name AS clan_tag FROM {sql.O}.teams) c ON c.team_id = p.clan_id",
            parameters,
            cancellationToken).ConfigureAwait(false);

        var ordered = rows
            .OrderByDescending(r => sort switch
            {
                "acc" => r.Double("acc"),
                "pp" => r.Double("pp"),
                _ => r.Long(sort),
            })
            .ThenBy(r => r.Long("player_id"))
            .ToList();

        var entries = new List<object?>(ordered.Count);
        for (var idx = 0; idx < ordered.Count; idx++)
        {
            var r = ordered[idx];
            var clanId = r.LongOrNull("clan_id");
            entries.Add(new JObj
            {
                { "rank", offset + idx + 1 },
                { "player_id", r.Long("player_id") },
                { "name", r.Text("name") },
                { "country", r.Text("country") },
                { "clan_id", clanId is > 0 ? clanId : null },
                { "clan_name", clanId is > 0 ? r.Str("clan_name") : null },
                { "clan_tag", clanId is > 0 ? r.Str("clan_tag") : null },
                { "tscore", r.Long("tscore") },
                { "rscore", r.Long("rscore") },
                { "pp", r.Long("pp") },
                { "acc", r.Double("acc") },
                { "plays", r.Long("plays") },
                { "playtime", r.Long("playtime") },
                { "max_combo", r.Long("max_combo") },
                { "xh_count", r.Long("xh_count") },
                { "x_count", r.Long("x_count") },
                { "sh_count", r.Long("sh_count") },
                { "s_count", r.Long("s_count") },
                { "a_count", r.Long("a_count") },
            });
        }

        return Respond.V2Success(entries, meta);
    }
}
