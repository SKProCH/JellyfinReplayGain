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

    [Fact]
    public void ForceDirectPlayOff_SetsQueryArgumentWhenClientDidNotSendIt()
    {
        var arguments = new Dictionary<string, object?>();

        ReplayGainPlaybackInfoFilter.ForceDirectPlayOff(arguments, null, hasQueryArgument: true);

        arguments.Should().ContainKey(ReplayGainPlaybackInfoFilter.EnableDirectPlayArgument)
            .WhoseValue.Should().Be(false);
    }

    [Fact]
    public void ForceDirectPlayOff_OverridesClientRequestAndBody()
    {
        var dto = new FakePlaybackInfoDto { EnableDirectPlay = true };
        var arguments = new Dictionary<string, object?> {
            [ReplayGainPlaybackInfoFilter.EnableDirectPlayArgument] = true
        };

        ReplayGainPlaybackInfoFilter.ForceDirectPlayOff(arguments, dto, hasQueryArgument: true);

        arguments[ReplayGainPlaybackInfoFilter.EnableDirectPlayArgument].Should().Be(false);
        dto.EnableDirectPlay.Should().BeFalse();
    }

    [Theory]
    [InlineData("MediaInfo", "GetPostedPlaybackInfo", true)]
    [InlineData("MediaInfo", "GetPlaybackInfo", false)]
    [InlineData("Videos", "GetPostedPlaybackInfo", false)]
    public void IsPostedPlaybackInfo_MatchesOnlyThePostedPlaybackInfoAction(string controller, string action, bool expected)
    {
        var descriptor = new ControllerActionDescriptor {
            ControllerName = controller,
            ActionName = action,
            Parameters = [new ParameterDescriptor { Name = ReplayGainPlaybackInfoFilter.EnableDirectPlayArgument, ParameterType = typeof(bool?) }]
        };
        var actionContext = new ActionContext(new DefaultHttpContext(), new RouteData(), descriptor);
        var context = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?>(), new object());

        ReplayGainPlaybackInfoFilter.IsPostedPlaybackInfo(context).Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetPlaybackUserId_WhenQueryOrBodyIdIsEmpty_UsesAuthenticatedUser(bool fromQuery)
    {
        var authenticatedUserId = Guid.NewGuid();
        var arguments = new Dictionary<string, object?>();
        var dto = new FakePlaybackInfoDto { UserId = fromQuery ? Guid.NewGuid() : Guid.Empty };
        if (fromQuery) {
            arguments["userId"] = Guid.Empty;
        }

        var context = CreateUserContext(authenticatedUserId, arguments, isAdministrator: true);

        ReplayGainPlaybackInfoFilter.GetPlaybackUserId(context, dto).Should().Be(authenticatedUserId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetPlaybackUserId_WhenRequestTargetsAnotherUser_RequiresAdministrator(bool isAdministrator)
    {
        var dto = new FakePlaybackInfoDto { UserId = Guid.NewGuid() };
        var context = CreateUserContext(Guid.NewGuid(), new Dictionary<string, object?>(), isAdministrator);

        ReplayGainPlaybackInfoFilter.GetPlaybackUserId(context, dto).Should().Be(isAdministrator ? dto.UserId : null);
    }

    private static ActionExecutingContext CreateUserContext(
        Guid authenticatedUserId, Dictionary<string, object?> arguments, bool isAdministrator)
    {
        var claims = new List<Claim> { new("Jellyfin-UserId", authenticatedUserId.ToString()) };
        if (isAdministrator) {
            claims.Add(new Claim(ClaimTypes.Role, "Administrator"));
        }

        var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        var actionContext = new ActionContext(httpContext, new RouteData(), new ControllerActionDescriptor());
        return new ActionExecutingContext(actionContext, [], arguments, new object());
    }

    [Fact]
    public void ForceDirectPlayOff_WithoutQueryParameter_OnlyUpdatesBody()
    {
        var dto = new FakePlaybackInfoDto();
        var arguments = new Dictionary<string, object?>();

        ReplayGainPlaybackInfoFilter.ForceDirectPlayOff(arguments, dto, hasQueryArgument: false);

        arguments.Should().BeEmpty();
        dto.EnableDirectPlay.Should().BeFalse();
    }

    [Fact]
    public void GetSkipReason_WhenServerCanTranscode_AllowsDisablingDirectPlay()
    {
        ReplayGainPlaybackInfoFilter.GetSkipReason(CreateRequest(), CreateAudioSource(), MediaType.Video)
            .Should().BeNull();
    }

    [Fact]
    public void GetSkipReason_WhenClientDisabledTranscoding_KeepsDirectPlay()
    {
        var request = CreateRequest() with { EnableTranscoding = false };

        ReplayGainPlaybackInfoFilter.GetSkipReason(request, CreateAudioSource(), MediaType.Video)
            .Should().NotBeNull();
    }

    [Fact]
    public void GetSkipReason_WhenUserMayNotTranscode_KeepsDirectPlay()
    {
        var source = CreateAudioSource();
        source.SupportsTranscoding = false;

        ReplayGainPlaybackInfoFilter.GetSkipReason(CreateRequest(), source, MediaType.Video)
            .Should().NotBeNull();
    }

    [Fact]
    public void GetSkipReason_WhenProfileCannotTranscodeThisMediaType_KeepsDirectPlay()
    {
        ReplayGainPlaybackInfoFilter.GetSkipReason(CreateRequest(), CreateAudioSource(), MediaType.Audio)
            .Should().NotBeNull();
    }

    [Theory]
    [InlineData(EncodingContext.Static, "ts", false)]
    [InlineData(EncodingContext.Streaming, "mp4", true)]
    public void GetSkipReason_WhenPlaybackPlannerCannotUseProfile_KeepsDirectPlay(
        EncodingContext encodingContext, string container, bool useMostCompatibleProfile)
    {
        var request = CreateRequest();
        var profile = request.Profile!.TranscodingProfiles[0];
        profile.Context = encodingContext;
        profile.Container = container;
        var source = CreateAudioSource();
        source.UseMostCompatibleTranscodingProfile = useMostCompatibleProfile;

        ReplayGainPlaybackInfoFilter.GetSkipReason(request, source, MediaType.Video).Should().NotBeNull();
    }

    [Fact]
    public void GetSkipReason_WhenRequestHasNoDeviceProfile_KeepsDirectPlay()
    {
        var request = CreateRequest() with { Profile = null };

        ReplayGainPlaybackInfoFilter.GetSkipReason(request, CreateAudioSource(), MediaType.Video)
            .Should().NotBeNull();
    }

    [Fact]
    public void GetSkipReason_WhenClientAlreadyDisabledDirectPlay_LeavesRequestAlone()
    {
        var request = CreateRequest() with { EnableDirectPlay = false };

        ReplayGainPlaybackInfoFilter.GetSkipReason(request, CreateAudioSource(), MediaType.Video)
            .Should().NotBeNull();
    }

    [Fact]
    public async Task PlaybackInfo_WhenMultipleVersionsAreAvailable_EvaluatesTheControllerResponse()
    {
        using var playback = new PlaybackRequest();
        var first = CreateAudioSource();
        first.Id = "first";
        var preferred = CreateAudioSource();
        preferred.Id = "preferred";
        playback.CacheMeasurement(preferred, 0);

        var enableDirectPlay = await playback.Run([first, preferred], [preferred, first]);

        enableDirectPlay.Should().BeTrue();
        preferred.SupportsDirectPlay.Should().BeFalse();
        first.SupportsDirectPlay.Should().BeTrue();
    }

    [Fact]
    public async Task PlaybackInfo_WhenOneVersionIsRequested_OverridesDirectPlayBeforePlanning()
    {
        using var playback = new PlaybackRequest();
        var other = CreateAudioSource();
        other.Id = "other";
        var selected = CreateAudioSource();
        selected.Id = "selected";
        playback.Dto.MediaSourceId = "SELECTED";
        playback.CacheMeasurement(selected, 0);

        var enableDirectPlay = await playback.Run([other, selected], [selected]);

        enableDirectPlay.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, -1, 1)]
    [InlineData(true, 0, 0)]
    [InlineData(false, 0, 1)]
    public async Task PlaybackInfo_UsesMeasurementForTheTrackJellyfinWouldSelect(
        bool hasMediaSourceId, int requestedIndex, int measuredIndex)
    {
        using var playback = new PlaybackRequest();
        var source = CreateAudioSource();
        source.Id = "selected";
        source.DefaultAudioStreamIndex = 1;
        source.MediaStreams = [
            new MediaStream { Type = MediaStreamType.Audio, Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, IsDefault = true }
        ];
        playback.Dto.MediaSourceId = hasMediaSourceId ? source.Id : null;
        playback.Dto.AudioStreamIndex = requestedIndex;
        playback.CacheMeasurement(source, measuredIndex);

        var enableDirectPlay = await playback.Run([source], [source]);

        enableDirectPlay.Should().BeFalse();
    }

    private static ReplayGainPlaybackInfoFilter.PlaybackInfoRequest CreateRequest()
    {
        return new ReplayGainPlaybackInfoFilter.PlaybackInfoRequest(
            EnableDirectPlay: null,
            EnableTranscoding: null,
            Profile: new DeviceProfile {
                TranscodingProfiles = [new TranscodingProfile { Type = DlnaProfileType.Video, Container = "ts" }]
            });
    }

    private static ReplayGainPlaybackInfoFilter CreateFilter()
    {
        var applicationPaths = new Mock<IApplicationPaths>();
        applicationPaths.Setup(paths => paths.DataPath).Returns(Path.GetTempPath());
        return new ReplayGainPlaybackInfoFilter(
            new LoudnessCacheStore(applicationPaths.Object, NullLogger<LoudnessCacheStore>.Instance),
            Mock.Of<ILibraryManager>(),
            Mock.Of<IMediaSourceManager>(),
            Mock.Of<IUserManager>(),
            NullLogger<ReplayGainPlaybackInfoFilter>.Instance);
    }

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

        public FakePlaybackInfoDto Dto { get; } = new() { DeviceProfile = CreateRequest().Profile };

        public void CacheMeasurement(MediaSourceInfo source, int streamIndex)
        {
            source.Path = Path.Combine(_directory.FullName, source.Id + ".mkv");
            File.WriteAllText(source.Path, "sample");
            var signatures = source.MediaStreams.Select(stream => new AudioStreamSignature { Index = stream.Index }).ToArray();
            _cache.Put(source.Path, FileSignature.FromFile(source.Path), signatures,
                [new LoudnessStreamResult { StreamIndex = streamIndex, InputI = -25 }], _config.MeasurementMethod);
        }

        public async Task<bool> Run(MediaSourceInfo[] sources, MediaSourceInfo[] responseSources)
        {
            var item = new Video { Id = Guid.NewGuid() };
            var user = new User("playback", "auth", "reset");
            var library = new Mock<ILibraryManager>();
            library.Setup(manager => manager.GetItemById<BaseItem>(item.Id, user)).Returns(item);
            var users = new Mock<IUserManager>();
            users.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
            var mediaSources = new Mock<IMediaSourceManager>();
            mediaSources.Setup(manager => manager.GetPlaybackMediaSources(item, user, true, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(sources);
            mediaSources.Setup(manager => manager.GetStaticMediaSources(item, false, user)).Returns(sources);
            var filter = new ReplayGainPlaybackInfoFilter(_cache, library.Object, mediaSources.Object, users.Object,
                NullLogger<ReplayGainPlaybackInfoFilter>.Instance);

            var context = CreateUserContext(user.Id, new Dictionary<string, object?> { ["playbackInfoDto"] = Dto }, false);
            context.RouteData.Values["itemId"] = item.Id;
            var descriptor = (ControllerActionDescriptor)context.ActionDescriptor;
            descriptor.ControllerName = "MediaInfo";
            descriptor.ActionName = "GetPostedPlaybackInfo";
            descriptor.Parameters = [new ParameterDescriptor { Name = "enableDirectPlay", ParameterType = typeof(bool?) }];
            var enableDirectPlay = true;
            await filter.ExecuteAsync(context, () => {
                context.ActionArguments.TryGetValue("enableDirectPlay", out var query);
                enableDirectPlay = query as bool? ?? Dto.EnableDirectPlay ?? true;
                var info = new PlaybackInfoResponse { MediaSources = responseSources };
                return Task.FromResult(new ActionExecutedContext(context, [], context.Controller) { Result = new OkObjectResult(info) });
            }, _config);

            return enableDirectPlay;
        }

        public void Dispose() => _directory.Delete(true);
    }

    private sealed class FakePlaybackInfoDto
    {
        public bool? EnableDirectPlay { get; set; }
        public Guid? UserId { get; set; }
        public DeviceProfile? DeviceProfile { get; set; }
        public string? MediaSourceId { get; set; }
        public int? AudioStreamIndex { get; set; }
    }
}
