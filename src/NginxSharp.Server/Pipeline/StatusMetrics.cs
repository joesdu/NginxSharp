namespace NginxSharp.Server.Pipeline;

internal static class StatusMetrics
{
    private static long s_active;
    private static long s_accepts;
    private static long s_handled;
    private static long s_requests;

    public static void BeginRequest()
    {
        _ = Interlocked.Increment(ref s_active);
        _ = Interlocked.Increment(ref s_accepts);
        _ = Interlocked.Increment(ref s_handled);
        _ = Interlocked.Increment(ref s_requests);
    }

    public static void EndRequest() => _ = Interlocked.Decrement(ref s_active);

    public static string Render()
    {
        long active = Interlocked.Read(ref s_active);
        long accepts = Interlocked.Read(ref s_accepts);
        long handled = Interlocked.Read(ref s_handled);
        long requests = Interlocked.Read(ref s_requests);
        return $"Active connections: {active}\n\nserver accepts handled requests\n {accepts} {handled} {requests}\n\nReading: 0 Writing: {active} Waiting: 0\n";
    }
}
