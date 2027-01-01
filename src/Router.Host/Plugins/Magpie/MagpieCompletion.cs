using Router.Contracts.Domain;

namespace Router.Host.Plugins.Magpie;

/// <summary>兼容原有非流式调用入口，实际解析统一交给协议响应转换器。</summary>
internal static class MagpieCompletion
{
    internal static Task<AdapterCompletion> ReadAsync(
        Stream stream,
        AdapterRequest request,
        TimeSpan idle,
        CancellationToken token)
        => MagpieProtocolResponse.ReadCompletionAsync(
            stream, request.Endpoint, request.Model, idle, token);
}
