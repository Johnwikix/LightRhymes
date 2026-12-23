using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Searchers.Helpers;

namespace Lyricify.Lyrics.Searchers
{
    /// <summary>
    /// 搜索提供者抽象类，提供统一搜索方法
    /// </summary>
    public abstract class Searcher : ISearcher
    {
        public abstract string Name { get; }

        public abstract string DisplayName { get; }

        public abstract Searchers SearcherType { get; }

        public abstract Task<List<ISearchResult>?> SearchForResults(string searchString);

        /// <summary>旧提供商等待真实任务后检查取消；网易云/QQ 覆盖此方法取消实际请求。</summary>
        public virtual async Task<List<ISearchResult>?> SearchForResults(string searchString, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await SearchForResults(searchString);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        public async Task<ISearchResult?> SearchForResult(ITrackMetadata track)
        {
            var search = await SearchForResults(track);

            // 没有搜到时，尝试完整搜索
            if (search is not { Count: > 0 })
                search = await SearchForResults(track, true);

            // 仍然没有搜到，直接返回 null
            if (search is not { Count: > 0 })
                return null;

            return search[0];
        }

        public Task<ISearchResult?> SearchForResult(ITrackMetadata track, CompareHelper.MatchType minimumMatch) => SearchForResult(track, minimumMatch, CancellationToken.None);

        public Task<ISearchResult?> SearchForResult(ITrackMetadata track, CompareHelper.MatchType minimumMatch,
            CancellationToken cancellationToken) => SearchForResult(track, minimumMatch, null, cancellationToken);

        public async Task<ISearchResult?> SearchForResult(ITrackMetadata track, CompareHelper.MatchType minimumMatch,
            Predicate<ISearchResult>? isCompatible, CancellationToken cancellationToken)
        {
            var queries = BuildSearchQueries(track);
            for (int i = 0; i < queries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var results = await SearchForResults(queries[i], cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (results is not { Count: > 0 })
                    continue;
                foreach (var result in results)
                    result.SetMatchType(CompareHelper.CompareTrack(track, result));
                var ordered = new List<ISearchResult>(results);
                ordered.Sort((x, y) => -((int)x.MatchType!).CompareTo((int)y.MatchType!));
                var match = FindMatch(ordered);
                if (match is not null)
                    return match;
            }
            return null;

            ISearchResult? FindMatch(List<ISearchResult> candidates)
            {
                foreach (var candidate in candidates)
                {
                    if (candidate.MatchType < minimumMatch)
                        break;
                    if (isCompatible is null || isCompatible(candidate))
                        return candidate;
                }
                return null;
            }
        }

        private static List<string> BuildSearchQueries(ITrackMetadata track)
        {
            var artist = track.Artist?.Replace(", ", " ");
            var newTitle = track.Title;
            if (newTitle?.Contains("(feat.") == true)
                newTitle = newTitle[..newTitle.IndexOf("(feat.")].Trim();
            if (newTitle?.Contains(" - feat.") == true)
                newTitle = newTitle[..newTitle.IndexOf(" - feat.")].Trim();
            var candidates = new[]
            {
                $"{track.Title} {artist} {track.Album}".Replace(" - ", " ").Trim(),
                $"{newTitle} {artist}".Replace(" - ", " ").Trim(),
                $"{newTitle}".Replace(" - ", " ").Trim(),
            };
            var queries = new List<string>(3);
            foreach (var query in candidates)
            {
                if (!string.IsNullOrEmpty(query) && !queries.Contains(query, StringComparer.Ordinal))
                    queries.Add(query);
            }
            return queries;
        }

        public async Task<List<ISearchResult>> SearchForResults(ITrackMetadata track)
        {
            return await SearchForResults(track, false);
        }

        public Task<List<ISearchResult>> SearchForResults(ITrackMetadata track, bool fullSearch) => SearchForResults(track, fullSearch, CancellationToken.None);

        public async Task<List<ISearchResult>> SearchForResults(ITrackMetadata track, bool fullSearch, CancellationToken cancellationToken)
        {
            var queries = BuildSearchQueries(track);
            var searchResults = new List<ISearchResult>();
            foreach (var query in queries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var results = await SearchForResults(query, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (results is { Count: > 0 })
                {
                    searchResults.AddRange(results);
                    if (!fullSearch)
                        break;
                }
            }

            foreach (var result in searchResults)
                result.SetMatchType(CompareHelper.CompareTrack(track, result));

            searchResults.Sort((x, y) => -((int)x.MatchType!).CompareTo((int)y.MatchType!));

            return searchResults;
        }
    }
}
