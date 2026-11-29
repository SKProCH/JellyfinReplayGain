using System.Collections.Concurrent;
using System.Linq.Expressions;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.ReplayGain;

// PlaybackInfoDto lives in the server's Jellyfin.Api assembly, outside the plugin SDK.
internal readonly struct PlaybackInfoBody {
    private const string EnableDirectPlayArgument = "enableDirectPlay";
    private const string DtoArgument = "playbackInfoDto";
    private static readonly ConcurrentDictionary<Type, Lazy<Accessors>> Cache = new();

    private readonly IDictionary<string, object?> _arguments;
    private readonly IList<ParameterDescriptor> _parameters;
    private readonly object? _dto;
    private readonly Accessors? _accessors;

    private PlaybackInfoBody(ActionExecutingContext context, object? dto) {
        _arguments = context.ActionArguments;
        _parameters = context.ActionDescriptor.Parameters;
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
    public string? MediaSourceId => GetArgument<string>("mediaSourceId") ?? _accessors?.MediaSourceId?.Invoke(_dto!);
    public int? AudioStreamIndex => GetArgument<int?>("audioStreamIndex") ?? _accessors?.AudioStreamIndex?.Invoke(_dto!);

    public void DisableDirectPlay() {
        // Query takes precedence where Jellyfin still exposes the obsolete parameter.
        if (_parameters.Any(static parameter => parameter.Name == EnableDirectPlayArgument)) {
            _arguments[EnableDirectPlayArgument] = false;
        }

        _accessors?.DisableDirectPlay?.Invoke(_dto!);
    }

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
        public readonly Func<object, string?>? MediaSourceId = CreateGetter<string?>(type, nameof(MediaSourceId));
        public readonly Func<object, int?>? AudioStreamIndex = CreateGetter<int?>(type, nameof(AudioStreamIndex));
        public readonly Action<object>? DisableDirectPlay = CreateDirectPlaySetter(type);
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

    private static Action<object>? CreateDirectPlaySetter(Type type) {
        var property = type.GetProperty(nameof(EnableDirectPlay));
        if (property?.SetMethod is not { IsPublic: true, IsStatic: false } setter || setter.GetParameters().Length != 1 ||
            (property.PropertyType != typeof(bool?) && property.PropertyType != typeof(bool))) {
            return null;
        }

        var target = Expression.Parameter(typeof(object));
        var disable = Expression.Convert(Expression.Constant(false), property.PropertyType);
        var write = Expression.Call(Expression.Convert(target, type), setter, disable);
        return Expression.Lambda<Action<object>>(write, target).Compile();
    }
}
