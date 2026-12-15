using System.Globalization;
using System.Text;

namespace NginxSharp.Server.Pipeline;

internal sealed class StatusMetrics
{
    private readonly long[] _responses = new long[6];
    private long _active;
    private long _requests;
    private long _bytes;
    private long _requestRejections;
    private long _connectionRejections;

    public void BeginRequest()
    {
        _ = Interlocked.Increment(ref _active);
        _ = Interlocked.Increment(ref _requests);
    }

    public void EndRequest(RequestContext ctx)
    {
        _ = Interlocked.Decrement(ref _active);
        int index = ctx.Status is >= 100 and <= 599 ? ctx.Status / 100 : 0;
        _ = Interlocked.Increment(ref _responses[index]);
        _ = Interlocked.Add(ref _bytes, ctx.Body?.BytesWritten ?? 0);
        if (ctx.LimitReqStatus == "REJECTED")
        {
            _ = Interlocked.Increment(ref _requestRejections);
        }
        if (ctx.LimitConnStatus == "REJECTED")
        {
            _ = Interlocked.Increment(ref _connectionRejections);
        }
    }

    public string Render()
    {
        long active = Interlocked.Read(ref _active);
        long requests = Interlocked.Read(ref _requests);
        return $"Active connections: {active}\n\nserver accepts handled requests\n {requests} {requests} {requests}\n\nReading: 0 Writing: {active} Waiting: 0\n";
    }

    public string RenderPrometheus()
    {
        var output = new StringBuilder(1024);
        void Sample(string name, long value) => output.Append("nginxsharp_").Append(name).Append(' ')
            .Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');

        void Metric(string name, string type, string help, long value)
        {
            _ = output.Append("# HELP nginxsharp_").Append(name).Append(' ').Append(help).Append('\n')
                .Append("# TYPE nginxsharp_").Append(name).Append(' ').Append(type).Append('\n');
            Sample(name, value);
        }

        Metric("http_requests_total", "counter", "HTTP requests started.", Interlocked.Read(ref _requests));
        Metric("http_requests_active", "gauge", "HTTP requests being processed.", Interlocked.Read(ref _active));
        Metric("http_response_bytes_total", "counter", "Response body bytes written after compression.", Interlocked.Read(ref _bytes));
        Metric("limit_req_rejected_total", "counter", "Requests rejected by limit_req.", Interlocked.Read(ref _requestRejections));
        Metric("limit_conn_rejected_total", "counter", "Requests rejected by limit_conn.", Interlocked.Read(ref _connectionRejections));
        _ = output.Append("# HELP nginxsharp_http_responses_total Completed requests by status class.\n# TYPE nginxsharp_http_responses_total counter\n");
        for (int i = 0; i < _responses.Length; i++)
        {
            string group = i == 0 ? "other" : $"{i}xx";
            Sample($"http_responses_total{{status=\"{group}\"}}", Interlocked.Read(ref _responses[i]));
        }

        return output.ToString();
    }
}
