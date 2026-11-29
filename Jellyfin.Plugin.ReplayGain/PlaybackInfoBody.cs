using System.Collections.Concurrent;
using System.Linq.Expressions;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.ReplayGain;

// PlaybackInfoDto lives in the server's Jellyfin.Api assembly, outside the plugin SDK.
internal readonly struct PlaybackInfoBody {
    private const string EnableDirectPlayArgument = "enableDirectPlay";
    private const string DtoArgument = "playbackInfoDto";
    private static readonly ConcurrentDictionary<Type, Lazy<Accessors>> Cache = new();

    private readonly IDictionary<string, object?> _arguments;
    private readonly object? _dto;
    private readonly Accessors? _accessors;

    private PlaybackInfoBody(ActionExecutingContext context, object? dto) {
        _arguments = context.ActionArguments;
        _dto = dto;
        _accessors = dto is null ? null : Cache.GetOrAdd(
            dto.GetType(), static type => new Lazy<Accessors>(() => new Accessors(type))).Value;
    }

    public static PlaybackInfoBody? GetPosted(ActionExecutingContext context) {
        if (context.ActionDescriptor is not ControllerActionDescriptor {
                ControllerName: "MediaInfo", ActionName: "GetPostedPlaybackInfo"
            }) {
            return null;
        }

        // The endpoint also accepts query parameters without a posted DTO.
        context.ActionArguments.TryGetValue(DtoArgument, out var dto);
        return new PlaybackInfoBody(context, dto);
    }

    public bool? EnableDirectPlay => GetArgument<bool?>(EnableDirectPlayArgument) ?? _accessors?.EnableDirectPlay?.Invoke(_dto!);
    public bool? EnableTranscoding => GetArgument<bool?>("enableTranscoding") ?? _accessors?.EnableTranscoding?.Invoke(_dto!);
    public DeviceProfile? DeviceProfile => _accessors?.DeviceProfile?.Invoke(_dto!);
    public string? LiveStreamId => GetArgument<string>("liveStreamId") ?? _accessors?.LiveStreamId?.Invoke(_dto!);
    public Guid? UserId => GetArgument<Guid?>("userId") ?? _accessors?.UserId?.Invoke(_dto!);
    public int? MaxStreamingBitrate => GetArgument<int?>("maxStreamingBitrate") ?? _accessors?.MaxStreamingBitrate?.Invoke(_dto!);
    public long? StartTimeTicks => GetArgument<long?>("startTimeTicks") ?? _accessors?.StartTimeTicks?.Invoke(_dto!);
    public int? MaxAudioChannels => GetArgument<int?>("maxAudioChannels") ?? _accessors?.MaxAudioChannels?.Invoke(_dto!);
    public bool? AllowVideoStreamCopy => GetArgument<bool?>("allowVideoStreamCopy") ?? _accessors?.AllowVideoStreamCopy?.Invoke(_dto!);
    public bool? AlwaysBurnInSubtitleWhenTranscoding => _accessors?.AlwaysBurnInSubtitleWhenTranscoding?.Invoke(_dto!);

    private T? GetArgument<T>(string name) {
        return _arguments.TryGetValue(name, out var value) && value is T typed ? typed : default;
    }

    // Lazy ensures concurrent first requests compile the delegates only once for this DTO type.
    private sealed class Accessors(Type type) {
        public readonly Func<object, bool?>? EnableDirectPlay = CreateGetter<bool?>(type, nameof(EnableDirectPlay));
        public readonly Func<object, bool?>? EnableTranscoding = CreateGetter<bool?>(type, nameof(EnableTranscoding));
        public readonly Func<object, DeviceProfile?>? DeviceProfile = CreateGetter<DeviceProfile?>(type, nameof(DeviceProfile));
        public readonly Func<object, string?>? LiveStreamId = CreateGetter<string?>(type, nameof(LiveStreamId));
        public readonly Func<object, Guid?>? UserId = CreateGetter<Guid?>(type, nameof(UserId));
        public readonly Func<object, int?>? MaxStreamingBitrate = CreateGetter<int?>(type, nameof(MaxStreamingBitrate));
        public readonly Func<object, long?>? StartTimeTicks = CreateGetter<long?>(type, nameof(StartTimeTicks));
        public readonly Func<object, int?>? MaxAudioChannels = CreateGetter<int?>(type, nameof(MaxAudioChannels));
        public readonly Func<object, bool?>? AllowVideoStreamCopy = CreateGetter<bool?>(type, nameof(AllowVideoStreamCopy));
        public readonly Func<object, bool?>? AlwaysBurnInSubtitleWhenTranscoding =
            CreateGetter<bool?>(type, nameof(AlwaysBurnInSubtitleWhenTranscoding));
    }

    private static Func<object, T>? CreateGetter<T>(Type type, string name) {
        var property = type.GetProperty(name);
        if (property?.GetMethod is not { IsPublic: true, IsStatic: false } getter ||
            getter.GetParameters().Length != 0 || !typeof(T).IsAssignableFrom(property.PropertyType)) {
            return null;
        }

        var target = Expression.Parameter(typeof(object));
        var read = Expression.Call(Expression.Convert(target, type), getter);
        return Expression.Lambda<Func<object, T>>(Expression.Convert(read, typeof(T)), target).Compile();
    }
}
