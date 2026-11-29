using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Entities.Audio;
using Microsoft.Extensions.Configuration;
using System.Net;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;
using Jellyfin.Plugin.ReplayGain.Loudness;
using Jellyfin.Plugin.ReplayGain.Loudnorm;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ReplayGain.Configuration;
using Jellyfin.Plugin.ReplayGain.Loudness.Models;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.ReplayGain.Tests.Playback;

public sealed class ReplayGainPlaybackInfoFilterTests
{
    [Fact]
    public void RequiresNormalization_WhenLoudnessCacheIsMissing_ReturnsFalse()
    {
        var source = CreateAudioSource();
        var filter = CreateFilter();

        filter.RequiresNormalization(source).Should().BeFalse();
    }

    [Fact]
    public void RequiresNormalization_WhenSourceHasNoPath_ReturnsFalse()
    {
        var source = CreateAudioSource();
        var filter = CreateFilter();

        filter.RequiresNormalization(source).Should().BeFalse();
    }

    [Fact]
    public void RequiresNormalization_WhenSourceHasNoAudio_ReturnsFalse()
    {
        var source = new MediaSourceInfo {
            MediaStreams = [new MediaStream { Type = MediaStreamType.Video }]
        };
        var filter = CreateFilter();

        filter.RequiresNormalization(source).Should().BeFalse();
    }

    [Fact]
    public void DirectPlayDecision_LeavesDirectStreamAvailable()
    {
        var source = CreateAudioSource();
        var filter = CreateFilter();

        filter.RequiresNormalization(source).Should().BeFalse();
        source.SupportsDirectPlay.Should().BeTrue();
        source.SupportsDirectStream.Should().BeTrue();
        source.SupportsTranscoding.Should().BeTrue();
    }

    [Theory]
    [InlineData("MediaInfo", "GetPostedPlaybackInfo", true)]
    [InlineData("MediaInfo", "GetPlaybackInfo", false)]
    [InlineData("Videos", "GetPostedPlaybackInfo", false)]
    public void GetPosted_OnlyBindsThePostedPlaybackInfoAction(string controller, string action, bool expected)
    {
        var descriptor = new ControllerActionDescriptor {
            ControllerName = controller,
            ActionName = action
        };
        var actionContext = new ActionContext(new DefaultHttpContext(), new RouteData(), descriptor);
        var arguments = new Dictionary<string, object?> { ["playbackInfoDto"] = new FakePlaybackInfoDto { StartTimeTicks = 3 } };
        var context = new ActionExecutingContext(actionContext, [], arguments, new object());

        (PlaybackInfoBody.GetPosted(context)?.StartTimeTicks).Should().Be(expected ? 3L : (long?)null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetPlaybackUserId_WhenQueryOrBodyIdIsEmpty_UsesAuthenticatedUser(bool fromQuery)
    {
        var authenticatedUserId = Guid.NewGuid();
        var arguments = new Dictionary<string, object?> {
            ["playbackInfoDto"] = new FakePlaybackInfoDto { UserId = fromQuery ? Guid.NewGuid() : Guid.Empty }
        };
        if (fromQuery) {
            arguments["userId"] = Guid.Empty;
        }

        var context = CreatePostedContext(arguments, authenticatedUserId: authenticatedUserId, isAdministrator: true);
        var body = PlaybackInfoBody.GetPosted(context)!.Value;

        ReplayGainPlaybackInfoFilter.GetPlaybackUserId(context, body.UserId).Should().Be(authenticatedUserId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetPlaybackUserId_WhenRequestTargetsAnotherUser_RequiresAdministrator(bool isAdministrator)
    {
        var dto = new FakePlaybackInfoDto { UserId = Guid.NewGuid() };
        var context = CreatePostedContext(new Dictionary<string, object?> { ["playbackInfoDto"] = dto }, isAdministrator: isAdministrator);
        var body = PlaybackInfoBody.GetPosted(context)!.Value;

        ReplayGainPlaybackInfoFilter.GetPlaybackUserId(context, body.UserId).Should().Be(isAdministrator ? dto.UserId : null);
    }

    private static ActionExecutingContext CreatePostedContext(
        Dictionary<string, object?> arguments, bool hasQueryParameter = true, Guid? authenticatedUserId = null, bool isAdministrator = false)
    {
        var claims = new List<Claim> { new("Jellyfin-UserId", (authenticatedUserId ?? Guid.NewGuid()).ToString()) };
        if (isAdministrator) {
            claims.Add(new Claim(ClaimTypes.Role, "Administrator"));
        }

        var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        var descriptor = new ControllerActionDescriptor {
            ControllerName = "MediaInfo",
            ActionName = "GetPostedPlaybackInfo",
            Parameters = hasQueryParameter ? [new ParameterDescriptor { Name = "enableDirectPlay", ParameterType = typeof(bool?) }] : []
        };
        var actionContext = new ActionContext(httpContext, new RouteData(), descriptor);
        return new ActionExecutingContext(actionContext, [], arguments, new object());
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public async Task PlaybackInfo_ReplacesOnlyTheMeasuredSourceWithAUsablePlan(
        bool encoderAvailable, bool allowTranscoding, bool audioPermission, bool replaced)
    {
        using var playback = new PlaybackRequest();
        var other = CreateAudioSource();
        other.Id = "other";
        var selected = CreateAudioSource();
        selected.Id = "selected";
        selected.DefaultAudioStreamIndex = 1;
        selected.MediaStreams = [
            new MediaStream { Type = MediaStreamType.Audio, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1 },
            new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, DeliveryUrl = "original" }
        ];
        playback.Dto.StartTimeTicks = 50_000_000;
        playback.CacheMeasurement(selected, 1);

        var response = await playback.Run([selected, other], encoderAvailable, allowTranscoding, audioPermission);

        selected.SupportsDirectPlay.Should().BeTrue();
        selected.MediaStreams[2].DeliveryUrl.Should().Be("original");
        response.MediaSources[1].Should().BeSameAs(other);
        response.MediaSources[0].SupportsDirectPlay.Should().Be(!replaced);
        if (replaced) {
            response.MediaSources[0].TranscodingUrl.Should().Contain("AudioStreamIndex=1&StartTimeTicks=50000000&PlaySessionId=session");
            response.MediaSources[0].MediaStreams[2].DeliveryUrl.Should().Be("replanned");
        } else {
            response.MediaSources[0].Should().BeSameAs(selected);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task AudioPlayback_UsesTheEncodedTrackAndAcceptsInferredMp3(int measuredIndex, bool replaced)
    {
        using var playback = new PlaybackRequest();
        playback.Dto.DeviceProfile = new DeviceProfile {
            TranscodingProfiles = [new TranscodingProfile { Type = DlnaProfileType.Audio, Container = "mp3", AudioCodec = null! }]
        };
        var source = CreateAudioSource();
        source.Id = "audio";
        source.MediaStreams = [
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Channels = 2, IsDefault = true },
            new MediaStream { Type = MediaStreamType.Audio, Index = 0, Channels = 2 }
        ];
        playback.CacheMeasurement(source, measuredIndex);

        var response = await playback.Run([source], true, true, audioOnly: true);

        response.MediaSources[0].SupportsDirectPlay.Should().Be(!replaced);
        if (replaced) {
            response.MediaSources[0].TranscodingUrl.Should().Contain("/stream.mp3?").And.NotContain("AudioCodec=");
        }
    }

    private static DeviceProfile CreateProfile()
    {
        return new DeviceProfile {
            TranscodingProfiles = [new TranscodingProfile { Type = DlnaProfileType.Video, Container = "ts", AudioCodec = "aac" }]
        };
    }

    private static ReplayGainPlaybackInfoFilter CreateFilter()
    {
        var applicationPaths = new Mock<IApplicationPaths>();
        applicationPaths.Setup(paths => paths.DataPath).Returns(Path.GetTempPath());
        return new ReplayGainPlaybackInfoFilter(
            new LoudnessCacheStore(applicationPaths.Object, NullLogger<LoudnessCacheStore>.Instance),
            Mock.Of<ILibraryManager>(),
            Mock.Of<IUserManager>(),
            Mock.Of<IDeviceManager>(),
            Mock.Of<IMediaEncoder>(),
            CreateEncodingHelper(),
            NullLogger<ReplayGainPlaybackInfoFilter>.Instance);
    }

    private static EncodingHelper CreateEncodingHelper() => new(
        Mock.Of<IApplicationPaths>(), Mock.Of<IMediaEncoder>(), Mock.Of<ISubtitleEncoder>(),
        new ConfigurationBuilder().Build(), Mock.Of<MediaBrowser.Common.Configuration.IConfigurationManager>(), Mock.Of<IPathManager>());

    private static MediaSourceInfo CreateAudioSource()
    {
        return new MediaSourceInfo {
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            MediaStreams = [new MediaStream { Type = MediaStreamType.Audio, Index = 0 }]
        };
    }

    private sealed class PlaybackRequest : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
        private readonly LoudnessCacheStore _cache;
        private readonly PluginConfiguration _config = new();

        public PlaybackRequest()
        {
            var paths = new Mock<IApplicationPaths>();
            paths.Setup(value => value.DataPath).Returns(_directory.FullName);
            _cache = new LoudnessCacheStore(paths.Object, NullLogger<LoudnessCacheStore>.Instance);
        }

        public FakePlaybackInfoDto Dto { get; } = new() { DeviceProfile = CreateProfile() };

        public void CacheMeasurement(MediaSourceInfo source, int streamIndex)
        {
            source.Path = Path.Combine(_directory.FullName, source.Id + ".mkv");
            File.WriteAllText(source.Path, "sample");
            var signatures = source.MediaStreams.Where(stream => stream.Type == MediaStreamType.Audio)
                .Select(stream => new AudioStreamSignature { Index = stream.Index, Channels = stream.Channels }).ToArray();
            _cache.Put(source.Path, FileSignature.FromFile(source.Path), signatures,
                [new LoudnessStreamResult { StreamIndex = streamIndex, InputI = -25 }], _config.MeasurementMethod);
        }

        public async Task<PlaybackInfoResponse> Run(MediaSourceInfo[] responseSources, bool encoderAvailable,
            bool allowTranscoding, bool audioPermission = true, bool audioOnly = false)
        {
            BaseItem item = audioOnly ? new Audio() : new Video();
            item.Id = Guid.NewGuid();
            var user = new User("playback", "auth", "reset");
            user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, true);
            user.SetPermission(PermissionKind.EnableAudioPlaybackTranscoding, audioPermission);
            var library = new Mock<ILibraryManager>();
            library.Setup(manager => manager.GetItemById<BaseItem>(item.Id, user)).Returns(item);
            var users = new Mock<IUserManager>();
            users.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
            var encoder = new Mock<IMediaEncoder>();
            encoder.Setup(service => service.CanEncodeToAudioCodec(audioOnly ? "mp3" : "aac")).Returns(encoderAvailable);
            using var services = new ServiceCollection()
                .AddSingleton(PlaybackInfoPlanner.Bind(typeof(Planner))!)
                .AddScoped<Planner>()
                .BuildServiceProvider(validateScopes: true);
            using var scope = services.CreateScope();
            var filter = new ReplayGainPlaybackInfoFilter(_cache, library.Object, users.Object, Mock.Of<IDeviceManager>(),
                encoder.Object, CreateEncodingHelper(), NullLogger<ReplayGainPlaybackInfoFilter>.Instance);

            var context = CreatePostedContext(new Dictionary<string, object?> { ["playbackInfoDto"] = Dto }, authenticatedUserId: user.Id);
            context.HttpContext.RequestServices = scope.ServiceProvider;
            context.ActionArguments["enableTranscoding"] = allowTranscoding;
            context.RouteData.Values["itemId"] = item.Id;
            var info = new PlaybackInfoResponse { MediaSources = responseSources, PlaySessionId = "session" };
            await filter.ExecuteAsync(context, () => Task.FromResult(
                new ActionExecutedContext(context, [], context.Controller) { Result = new OkObjectResult(info) }), _config);
            return info;
        }

        public void Dispose() => _directory.Delete(true);
    }

    public sealed class Planner
    {
        public void SetDeviceSpecificData(BaseItem item, MediaSourceInfo source, DeviceProfile profile,
            ClaimsPrincipal principal, int? maxBitrate, long startTimeTicks, string mediaSourceId, int? audioStreamIndex,
            int? subtitleStreamIndex, int? maxAudioChannels, string playSessionId, Guid userId, bool enableDirectPlay,
            bool enableDirectStream, bool enableTranscoding, bool allowVideoStreamCopy, bool allowAudioStreamCopy,
            bool alwaysBurnInSubtitleWhenTranscoding, IPAddress address)
        {
            source.SupportsDirectPlay = enableDirectPlay;
            source.SupportsDirectStream = enableDirectStream;
            source.SupportsTranscoding = enableTranscoding;
            source.DefaultAudioStreamIndex = audioStreamIndex;
            if (item is Audio) {
                source.TranscodingContainer = "mp3";
                source.TranscodingUrl = $"/audio/{item.Id}/stream.mp3?PlaySessionId={playSessionId}";
                return;
            }

            source.TranscodingContainer = "ts";
            source.TranscodingUrl = $"/videos/{item.Id}/stream.ts?AudioCodec=aac&AudioStreamIndex={audioStreamIndex}&StartTimeTicks={startTimeTicks}&PlaySessionId={playSessionId}";
            source.MediaStreams[2].DeliveryUrl = "replanned";
        }
    }

    private sealed class FakePlaybackInfoDto
    {
        public Guid? UserId { get; set; }
        public DeviceProfile? DeviceProfile { get; set; }
        public long? StartTimeTicks { get; set; }
    }
}
