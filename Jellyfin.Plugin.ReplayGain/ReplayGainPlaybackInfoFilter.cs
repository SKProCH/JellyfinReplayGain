using System.Text.Json;
using Jellyfin.Data;
using MediaBrowser.Controller.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.WebUtilities;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ReplayGain.Loudness;
using Jellyfin.Plugin.ReplayGain.Loudnorm;
using Jellyfin.Plugin.ReplayGain.Configuration;
using Jellyfin.Plugin.ReplayGain.Loudness.Models;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ReplayGain;

public sealed class ReplayGainPlaybackInfoFilter(
    LoudnessCacheStore loudnessCache,
    ILibraryManager libraryManager,
    IUserManager userManager,
    IDeviceManager deviceManager,
    IMediaEncoder mediaEncoder,
    EncodingHelper encodingHelper,
    ILogger<ReplayGainPlaybackInfoFilter> logger) : IAsyncActionFilter {
    private const string UserIdClaimType = "Jellyfin-UserId";
    private const string AdministratorRole = "Administrator";

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next) {
        return ExecuteAsync(context, next, ReplayGainPlugin.Instance?.Configuration);
    }

    internal async Task ExecuteAsync(
        ActionExecutingContext context, ActionExecutionDelegate next, PluginConfiguration? config) {
        var executed = await next();
        if (config is not { Enabled: true } || executed.Canceled || executed.Exception is not null ||
            !TryGetPlaybackInfo(executed.Result, out var info) || string.IsNullOrEmpty(info.PlaySessionId)) {
            return;
        }

        try {
            ReplanResponse(context, info, config);
        } catch (Exception ex) {
            logger.LogWarning(ex, "ReplayGain could not replan the PlaybackInfo response");
        }
    }

    private void ReplanResponse(ActionExecutingContext context, PlaybackInfoResponse info, PluginConfiguration config) {
        if (PlaybackInfoBody.GetPosted(context) is not { } body || body.EnableDirectPlay == false ||
            body.EnableTranscoding == false || !string.IsNullOrWhiteSpace(body.LiveStreamId) ||
            !Guid.TryParse(Convert.ToString(context.RouteData.Values["itemId"]), out var itemId)) {
            return;
        }

        var http = context.HttpContext;
        var profile = body.DeviceProfile ?? deviceManager.GetCapabilities(http.User.FindFirst("Jellyfin-DeviceId")?.Value)?.DeviceProfile;
        if (profile is null || GetPlaybackUserId(context, body.UserId) is not { } userId ||
            userManager.GetUserById(userId) is not { } user ||
            libraryManager.GetItemById<BaseItem>(itemId, user) is not { } item ||
            item.MediaType is not (MediaType.Video or MediaType.Audio) ||
            !user.HasPermission(PermissionKind.EnableAudioPlaybackTranscoding) ||
            http.RequestServices?.GetService(typeof(PlaybackInfoPlanner)) is not PlaybackInfoPlanner planner ||
            http.RequestServices.GetService(planner.ServiceType) is not { } helper) {
            return;
        }

        var video = item.MediaType == MediaType.Video;
        var canEncodeVideo = !video || user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding);
        MediaSourceInfo[]? replacements = null;
        for (var i = 0; i < info.MediaSources.Count; i++) {
            var source = info.MediaSources[i];
            if (!source.SupportsDirectPlay || source.RequiresOpening || !string.IsNullOrEmpty(source.LiveStreamId) ||
                source.IsInfiniteStream || string.IsNullOrEmpty(source.Id) || !source.SupportsTranscoding) {
                continue;
            }

            var audioIndex = video ? source.DefaultAudioStreamIndex
                : encodingHelper.GetMediaStream(source.MediaStreams, null, MediaStreamType.Audio, true)?.Index;
            if (audioIndex is not >= 0 || !RequiresNormalization(source, audioIndex, config, out _)) {
                continue;
            }

            // Jellyfin mutates nested subtitle and attachment data as well as the source itself.
            var candidate = JsonSerializer.Deserialize<MediaSourceInfo>(JsonSerializer.SerializeToUtf8Bytes(source))!;
            candidate.DefaultAudioIndexSource = source.DefaultAudioIndexSource;
            candidate.TranscodingUrl = null;
            candidate.TranscodingContainer = null;
            planner.Replan(helper, item, candidate, profile, http.User, body, info.PlaySessionId!, userId,
                video ? audioIndex : null, http.GetNormalizedRemoteIP());
            if ((video && candidate.DefaultAudioStreamIndex != audioIndex) ||
                !IsUsablePlan(candidate, profile, video ? DlnaProfileType.Video : DlnaProfileType.Audio,
                    canEncodeVideo, body.AllowVideoStreamCopy != false)) {
                continue;
            }

            replacements ??= info.MediaSources.ToArray();
            replacements[i] = candidate;
        }

        if (replacements is not null) {
            info.MediaSources = replacements;
        }
    }

    private bool IsUsablePlan(MediaSourceInfo candidate, DeviceProfile profile, DlnaProfileType type,
        bool canEncodeVideo, bool allowVideoStreamCopy) {
        if (candidate.SupportsDirectPlay || candidate.SupportsDirectStream || !candidate.SupportsTranscoding ||
            string.IsNullOrEmpty(candidate.TranscodingContainer) || string.IsNullOrEmpty(candidate.TranscodingUrl)) {
            return false;
        }

        var url = candidate.TranscodingUrl.AsSpan();
        var separator = url.IndexOf('?');
        if (separator < 0) {
            return false;
        }

        var query = QueryHelpers.ParseQuery(candidate.TranscodingUrl[separator..]);
        var codecs = query.TryGetValue("AudioCodec", out var audioCodecs) ? audioCodecs.ToString() : null;
        if (string.IsNullOrEmpty(codecs)) {
            var extension = Path.GetExtension(url[..separator]);
            if (type != DlnaProfileType.Audio || candidate.TranscodingSubProtocol != MediaStreamProtocol.http ||
                extension.Length <= 1 || !extension[1..].Equals(candidate.TranscodingContainer, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }

            codecs = encodingHelper.InferAudioCodec(extension[1..].ToString());
        }

        var outputAudioCodec = codecs.Split(',').FirstOrDefault(mediaEncoder.CanEncodeToAudioCodec);
        if (outputAudioCodec is null) {
            return false;
        }

        var videoCodec = candidate.VideoStream?.Codec;
        if (!canEncodeVideo && (!allowVideoStreamCopy || string.IsNullOrEmpty(videoCodec) ||
            !query.TryGetValue("VideoCodec", out var videoCodecs) ||
            !videoCodecs.ToString().Split(',').Contains(videoCodec, StringComparer.OrdinalIgnoreCase) ||
            (candidate.DefaultSubtitleStreamIndex is >= 0 && candidate.MediaStreams.Any(stream =>
                stream.Type == MediaStreamType.Subtitle && stream.Index == candidate.DefaultSubtitleStreamIndex &&
                stream.DeliveryMethod == SubtitleDeliveryMethod.Encode)))) {
            return false;
        }

        foreach (var entry in profile.TranscodingProfiles) {
            if (entry.Type == type && entry.Context == EncodingContext.Streaming &&
                entry.Protocol == candidate.TranscodingSubProtocol &&
                string.Equals(entry.Container, candidate.TranscodingContainer, StringComparison.OrdinalIgnoreCase) &&
                (canEncodeVideo || entry.VideoCodec.Split(',').Contains(videoCodec!, StringComparer.OrdinalIgnoreCase)) &&
                (entry.AudioCodec ?? entry.Container).Split(',').Contains(outputAudioCodec, StringComparer.OrdinalIgnoreCase)) {
                return true;
            }
        }

        return false;
    }

    internal static Guid? GetPlaybackUserId(ActionExecutingContext context, Guid? requestedUserId) {
        var principal = context.HttpContext.User;
        Guid.TryParse(principal.FindFirst(UserIdClaimType)?.Value, out var authenticatedUserId);
        if (requestedUserId is not { } id || id == Guid.Empty) {
            return authenticatedUserId != Guid.Empty ? authenticatedUserId : null;
        }

        // MediaInfoController only allows administrators to request playback on behalf of another user.
        return id == authenticatedUserId || principal.IsInRole(AdministratorRole) ? id : null;
    }

    internal bool RequiresNormalization(MediaSourceInfo mediaSource) {
        return RequiresNormalization(mediaSource, null, ReplayGainPlugin.Instance?.Configuration, out _);
    }

    private bool RequiresNormalization(
        MediaSourceInfo mediaSource, int? audioStreamIndex, PluginConfiguration? config, out string reason) {
        if (mediaSource.MediaStreams.All(stream => stream.Type != MediaStreamType.Audio)) {
            reason = "the source has no audio stream";
            return false;
        }

        if (string.IsNullOrWhiteSpace(mediaSource.Path)) {
            reason = "the source has no media path";
            return false;
        }

        if (config is null) {
            reason = "the plugin configuration is unavailable";
            return false;
        }

        var signatures = mediaSource.MediaStreams
            .Where(stream => stream.Type == MediaStreamType.Audio)
            .Select(stream => new AudioStreamSignature {
                Index = stream.Index,
                Codec = stream.Codec,
                Language = stream.Language,
                Channels = stream.Channels,
                SampleRate = stream.SampleRate
            })
            .ToArray();
        var signature = FileSignature.FromFile(mediaSource.Path);
        if (!loudnessCache.TryGet(mediaSource.Path, signature, signatures, config.MeasurementMethod, out var result)) {
            reason = "no matching loudness cache entry exists";
            return false;
        }

        var selectedIndex = audioStreamIndex ?? mediaSource.GetDefaultAudioStream(mediaSource.DefaultAudioStreamIndex)?.Index;
        var stream = selectedIndex.HasValue
            ? result.Streams.FirstOrDefault(value => value.StreamIndex == selectedIndex.Value)
            : null;
        if (stream is null) {
            reason = $"the loudness cache has no result for audio stream {selectedIndex?.ToString() ?? "<none>"}";
            return false;
        }

        if (!config.PreserveDynamicRange) {
            reason = string.Empty;
            return true;
        }

        var gain = ReplayGainTranscodeManager.CalculatePeakSafeGain(
            config.LoudnormIntegratedLoudness,
            config.LoudnormTruePeak,
            stream.InputI,
            stream.InputTp);
        if (double.IsFinite(gain) && gain != 0) {
            reason = string.Empty;
            return true;
        }

        reason = $"constant-gain mode produced no finite non-zero gain ({gain} dB)";
        return false;
    }

    private static bool TryGetPlaybackInfo(IActionResult? actionResult, out PlaybackInfoResponse playbackInfo) {
        playbackInfo = null!;
        if (actionResult is not ObjectResult { Value: PlaybackInfoResponse value }) {
            return false;
        }

        playbackInfo = value;
        return value.ErrorCode is null;
    }
}
