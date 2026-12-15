using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Model;

internal sealed record CgiSettings(string Protocol, Upstreams.UpstreamGroup Group, CgiParameter[] Parameters, TimeSpan ReadTimeout);

internal sealed record CgiParameter(string Name, ComplexValue Value, bool IfNotEmpty);
