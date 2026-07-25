/*
 * This file contains logic ported from the TwitchNoSub project.
 *
 * Original project: https://github.com/besuper/TwitchNoSub
 * Original author: besuper
 * Licensed under the Apache License, Version 2.0
 *
 * This file was modified by teich0psia
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using TwitchDownloaderCore.Interfaces;
using TwitchDownloaderCore.TwitchObjects.Gql;

namespace TwitchDownloaderCore.Services
{
    public static class UnsubVodService
    {
        private static readonly HttpClient HttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        private static readonly Dictionary<string, (string Name, string Resolution, int Bandwidth)> Resolutions = new()
        {
            { "chunked", ("1080p60", "1920x1080", 8000000) },
            { "1080p30", ("1080p30", "1920x1080", 3000000) },
            { "720p60", ("720p60", "1280x720", 4500000) },
            { "720p30", ("720p30", "1280x720", 2000000) },
            { "480p30", ("480p30", "852x480", 1200000) },
            { "360p30", ("360p30", "640x360", 600000) },
            { "160p30", ("160p30", "284x160", 230000) },
            { "audio_only", ("audio_only", null, 160000) }
        };

        public static async Task<string> GetVideoPlaylist(long videoId, ITaskLogger logger)
        {
            var videoInfoResponse = await GetVideoInfo(videoId);
            if (videoInfoResponse.data.video == null)
            {
                return null;
            }

            var videoInfo = videoInfoResponse.data.video;
            if (string.IsNullOrWhiteSpace(videoInfo.seekPreviewsURL))
            {
                logger.LogInfo("VOD is not processed. It may not be available for unsubscribed download.");
                return null;
            }

            if (!TryParseVodPathParts(videoInfo.seekPreviewsURL, out var domain, out var vodSpecialId))
            {
                return null;
            }

            var validQualities = await GetValidQualities(videoId, videoInfo, domain, vodSpecialId);
            if (validQualities.Count == 0)
            {
                logger.LogInfo("No valid unsubscribed qualities found.");
                return null;
            }

            return BuildPlaylist(validQualities);
        }

        private static async Task<GqlVideoResponseUnsub> GetVideoInfo(long videoId)
        {
            var request = new HttpRequestMessage()
            {
                RequestUri = new Uri("https://gql.twitch.tv/gql"),
                Method = HttpMethod.Post,
                Content = new StringContent("{\"query\":\"query{video(id:\\\"" + videoId + "\\\"){broadcastType,createdAt,seekPreviewsURL,owner{login}}}\",\"variables\":{}}", Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Client-ID", "kimne78kx3ncx6brgo4mv6wki5h1ko");
            using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<GqlVideoResponseUnsub>();
        }

        private static bool TryParseVodPathParts(string seekPreviewsUrl, out string domain, out string vodSpecialId)
        {
            var urlParts = seekPreviewsUrl.Replace("https://", "").Split('/');
            domain = urlParts[0];
            vodSpecialId = string.Empty;

            var storyboardPathIndex = Array.FindIndex(urlParts, x => x.Contains("storyboards", StringComparison.Ordinal));
            if (storyboardPathIndex <= 0)
            {
                return false;
            }

            vodSpecialId = urlParts[storyboardPathIndex - 1];
            return true;
        }

        private static async Task<ConcurrentDictionary<string, (string Name, string Resolution, int Bandwidth)>> GetValidQualities(long videoId, GqlVideoUnsub videoInfo, string domain, string vodSpecialId)
        {
            var validQualities = new ConcurrentDictionary<string, (string Name, string Resolution, int Bandwidth)>();
            var daysDifference = (DateTime.UtcNow - videoInfo.createdAt).TotalDays;
            var broadcastType = videoInfo.broadcastType?.ToLowerInvariant();

            var tasks = Resolutions.Select(async quality =>
            {
                var url = BuildQualityUrl(videoId, videoInfo, domain, vodSpecialId, quality.Key, broadcastType, daysDifference);
                if (url != null && await IsValidUrl(url))
                {
                    validQualities[url] = quality.Value;
                }
            });

            await Task.WhenAll(tasks);
            return validQualities;
        }

        private static string BuildQualityUrl(long videoId, GqlVideoUnsub videoInfo, string domain, string vodSpecialId, string qualityKey, string broadcastType, double daysDifference)
        {
            if (broadcastType == "highlight")
            {
                return $"https://{domain}/{vodSpecialId}/{qualityKey}/highlight-{videoId}.m3u8";
            }

            if (broadcastType == "upload" && daysDifference > 7)
            {
                return $"https://{domain}/{videoInfo.owner.login}/{videoId}/{vodSpecialId}/{qualityKey}/index-dvr.m3u8";
            }

            return $"https://{domain}/{vodSpecialId}/{qualityKey}/index-dvr.m3u8";
        }

        private static string BuildPlaylist(ConcurrentDictionary<string, (string Name, string Resolution, int Bandwidth)> validQualities)
        {
            var playlistBuilder = new StringBuilder();
            playlistBuilder.AppendLine("#EXTM3U");

            var orderedQualities = Resolutions.Where(q => validQualities.Keys.Any(url => url.Contains($"/{q.Key}/", StringComparison.Ordinal)));
            foreach (var quality in orderedQualities)
            {
                var qualityInfo = quality.Value;
                var url = validQualities.Keys.First(candidate => candidate.Contains($"/{quality.Key}/", StringComparison.Ordinal));

                if (quality.Key == "audio_only")
                {
                    playlistBuilder.AppendLine($"#EXT-X-STREAM-INF:BANDWIDTH={qualityInfo.Bandwidth},CODECS=\"mp4a.40.2\",VIDEO=\"audio_only\",NAME=\"Audio Only\"");
                }
                else
                {
                    playlistBuilder.AppendLine($"#EXT-X-STREAM-INF:BANDWIDTH={qualityInfo.Bandwidth},RESOLUTION={qualityInfo.Resolution},CODECS=\"avc1.64002A,mp4a.40.2\",FRAME-RATE=60.000,NAME=\"{qualityInfo.Name}\"");
                }

                playlistBuilder.AppendLine(url);
            }

            return playlistBuilder.ToString();
        }

        private static async Task<bool> IsValidUrl(string url)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, url);
                using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }
    }
}
