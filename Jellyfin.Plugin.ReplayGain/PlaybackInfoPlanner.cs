using System.Linq.Expressions;
using System.Net;
using System.Security.Claims;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.ReplayGain;

internal sealed class PlaybackInfoPlanner {
    private readonly Plan _plan;

    private PlaybackInfoPlanner(Type serviceType, Plan plan) {
        ServiceType = serviceType;
        _plan = plan;
    }

    public Type ServiceType { get; }

    internal static PlaybackInfoPlanner? Bind(Type? type) {
        if (type is null) {
            return null;
        }

        var signature = typeof(Plan).GetMethod("Invoke")!.GetParameters();
        var arguments = signature.Select(parameter => Expression.Parameter(parameter.ParameterType, parameter.Name)).ToArray();
        var method = type?.GetMethod("SetDeviceSpecificData", arguments.Skip(1).Select(argument => argument.Type).ToArray());
        if (method is null || method.IsStatic || method.ReturnType != typeof(void)) {
            return null;
        }

        var call = Expression.Call(Expression.Convert(arguments[0], type!), method, arguments.Skip(1));
        return new PlaybackInfoPlanner(type!, Expression.Lambda<Plan>(call, arguments).Compile());
    }

    public void Replan(object helper, BaseItem item, MediaSourceInfo source, DeviceProfile profile, ClaimsPrincipal principal,
        PlaybackInfoBody body, string playSessionId, Guid userId, int? audioIndex, IPAddress ipAddress) {
        _plan(helper, item, source, profile, principal, body.MaxStreamingBitrate ?? profile.MaxStreamingBitrate,
            body.StartTimeTicks ?? 0, source.Id, audioIndex, source.DefaultSubtitleStreamIndex ?? -1, body.MaxAudioChannels,
            playSessionId, userId, false, false, true, body.AllowVideoStreamCopy != false, false,
            body.AlwaysBurnInSubtitleWhenTranscoding == true, ipAddress);
    }

    private delegate void Plan(object helper, BaseItem item, MediaSourceInfo source, DeviceProfile profile,
        ClaimsPrincipal principal, int? maxBitrate, long startTimeTicks, string mediaSourceId, int? audioStreamIndex,
        int? subtitleStreamIndex, int? maxAudioChannels, string playSessionId, Guid userId, bool enableDirectPlay,
        bool enableDirectStream, bool enableTranscoding, bool allowVideoStreamCopy, bool allowAudioStreamCopy,
        bool alwaysBurnInSubtitleWhenTranscoding, IPAddress ipAddress);
}
