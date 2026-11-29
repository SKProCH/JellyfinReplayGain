using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ReplayGain.Loudness;
using Jellyfin.Plugin.ReplayGain.Loudnorm;
using Jellyfin.Plugin.ReplayGain.Configuration;
using Jellyfin.Plugin.ReplayGain.Loudness.Models;
using MediaBrowser.Controller.Entities;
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
    IMediaSourceManager mediaSourceManager,
    IUserManager userManager,
    ILogger<ReplayGainPlaybackInfoFilter> logger) : IAsyncActionFilter {
    private const string UserIdClaimType = "Jellyfin-UserId";
    private const string AdministratorRole = "Administrator";

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next) {
        return ExecuteAsync(context, next, ReplayGainPlugin.Instance?.Configuration);
    }

    internal async Task ExecuteAsync(
        ActionExecutingContext context, ActionExecutionDelegate next, PluginConfiguration? config) {
        if (config is not { Enabled: true }) {
            await next();
            return;
        }

        // Disabling direct play has to happen before the server builds the stream info. If it is only flipped on the
        // response, the server has already planned direct play and returns a source that claims direct stream support
        // without a TranscodingUrl, so clients fall back to a progressive stream that ignores the selected audio track
        // and start position and cannot be seeked.
        var decidedBeforeExecution = false;
        try {
            if (PlaybackInfoBody.GetPosted(context) is { } body) {
                decidedBeforeExecution = await DecideBeforeExecutionAsync(context, body, config);
            }
        } catch (Exception ex) {
            logger.LogWarning(ex, "ReplayGain could not evaluate the PlaybackInfo request before execution");
        }

        var executedContext = await next();
        if (decidedBeforeExecution || !TryGetPlaybackInfo(executedContext.Result, out var playbackInfo)) {
            return;
        }

        if (!Guid.TryParse(Convert.ToString(context.RouteData.Values["itemId"]), out var itemId)) {
            return;
        }

        // Fallback for requests that could not be decided up front (GET PlaybackInfo, no posted device profile, ...).
        foreach (var mediaSource in playbackInfo.MediaSources) {
            if (!mediaSource.SupportsDirectPlay) {
                logger.LogDebug(
                    "ReplayGain matched PlaybackInfo for item {ItemId}, source {SourceId}, but did not change it: direct play is already disabled",
                    itemId, mediaSource.Id);
                continue;
            }

            if (mediaSource is { SupportsDirectStream: false, SupportsTranscoding: false }) {
                logger.LogDebug(
                    "ReplayGain matched PlaybackInfo for item {ItemId}, source {SourceId}, but did not change it: direct stream and transcoding are unavailable",
                    itemId, mediaSource.Id);
                continue;
            }

            if (!RequiresNormalization(mediaSource, null, config, out var reason)) {
                logger.LogDebug(
                    "ReplayGain matched PlaybackInfo for item {ItemId}, source {SourceId}, but did not change it: {Reason}",
                    itemId, mediaSource.Id, reason);
                continue;
            }

            mediaSource.SupportsDirectPlay = false;
            logger.LogInformation(
                "ReplayGain disabled direct play for item {ItemId}, source {SourceId}, path {Path} to allow loudness adjustment",
                itemId, mediaSource.Id, mediaSource.Path);
        }
    }

    /// <summary>
    /// Evaluates a posted PlaybackInfo request before the server builds its stream info and, when the selected audio
    /// stream needs loudness adjustment, makes the server build the response as if the client sent enableDirectPlay=false.
    /// </summary>
    /// <returns>true if the request was fully evaluated and the response-side fallback must not run.</returns>
    private async Task<bool> DecideBeforeExecutionAsync(
        ActionExecutingContext context, PlaybackInfoBody body, PluginConfiguration config) {
        if (body.EnableDirectPlay == false || body.EnableTranscoding == false) {
            return true;
        }

        var profile = body.DeviceProfile;
        if (profile is null || !string.IsNullOrWhiteSpace(body.LiveStreamId)) {
            return false;
        }

        if (!Guid.TryParse(Convert.ToString(context.RouteData.Values["itemId"]), out var itemId)) {
            return false;
        }

        var userId = GetPlaybackUserId(context, body.UserId);
        if (userId is null || userManager.GetUserById(userId.Value) is not { } user ||
            libraryManager.GetItemById<BaseItem>(itemId, user) is not { } item || item is not IHasMediaSources) {
            return false;
        }

        var mediaSourceId = body.MediaSourceId;
        var sources = await mediaSourceManager.GetPlaybackMediaSources(item, user, true, true, context.HttpContext.RequestAborted);
        MediaSourceInfo? selected = null;
        foreach (var source in sources) {
            if (!string.IsNullOrWhiteSpace(mediaSourceId) &&
                !string.Equals(source.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            if (selected is not null) {
                // The override affects every candidate. Let Jellyfin pick and evaluate the resulting sources individually.
                return false;
            }

            selected = source;
        }

        if (selected is null || selected.RequiresOpening) {
            return false;
        }

        var mediaType = item.MediaType;
        var skipReason = GetSkipReason(profile, selected, mediaType);
        if (skipReason is not null) {
            logger.LogDebug(
                "ReplayGain did not change the PlaybackInfo request for item {ItemId}, source {SourceId}: {Reason}",
                itemId, selected.Id, skipReason);
            return true;
        }

        // Video playback only honors the requested track for the matching media source. The audio planner uses
        // the source's default stream regardless of the request index.
        var requestedAudioIndex = mediaType == MediaType.Video && !string.IsNullOrWhiteSpace(mediaSourceId)
            ? body.AudioStreamIndex
            : null;
        var defaultAudioIndex = mediaType == MediaType.Video ? selected.DefaultAudioStreamIndex : null;
        var selectedAudioIndex = selected.GetDefaultAudioStream(requestedAudioIndex ?? defaultAudioIndex)?.Index;
        if (!RequiresNormalization(selected, selectedAudioIndex, config, out var reason)) {
            logger.LogDebug(
                "ReplayGain left direct play enabled for item {ItemId}, source {SourceId}: {Reason}",
                itemId, selected.Id, reason);
            return true;
        }

        body.DisableDirectPlay();
        logger.LogInformation(
            "ReplayGain requested PlaybackInfo without direct play for item {ItemId}, source {SourceId}, path {Path} to allow loudness adjustment",
            itemId, selected.Id, selected.Path);
        return true;
    }

    /// <summary>
    /// Returns why direct play must not be disabled up front, or null if it may be. Disabling direct play is only safe
    /// when the server can produce a transcoding URL instead; otherwise the source could end up with no playable method.
    /// </summary>
    internal static string? GetSkipReason(DeviceProfile deviceProfile, MediaSourceInfo source, MediaType mediaType) {
        if (!source.SupportsTranscoding) {
            return "transcoding is not allowed for this user or source";
        }

        var profileType = mediaType switch {
            MediaType.Video => DlnaProfileType.Video,
            MediaType.Audio => DlnaProfileType.Audio,
            _ => (DlnaProfileType?)null
        };
        if (profileType is null) {
            return $"media type {mediaType} is not handled";
        }

        if (!deviceProfile.TranscodingProfiles.Any(profile =>
                profile.Type == profileType && profile.Context == EncodingContext.Streaming &&
                (profileType != DlnaProfileType.Video || !source.UseMostCompatibleTranscodingProfile ||
                 string.Equals(profile.Container, "ts", StringComparison.OrdinalIgnoreCase)))) {
            return $"the device profile has no compatible streaming {profileType} transcoding profile";
        }

        return null;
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
