using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Translation;

namespace QuickTranslate.Infrastructure.Translation;

/// <summary>Defer client creation until a cache miss and dispose it when enumeration ends.</summary>
internal sealed class ScopedTranslationProvider(IServiceScopeFactory scopes) : ITranslationProvider
{
    public string Name => CustomOpenAiTranslationProvider.ProviderName;

    public async IAsyncEnumerable<TranslationChunk> TranslateAsync(
        TranslationRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = scopes.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<CustomOpenAiTranslationProvider>();
        await foreach (var chunk in provider.TranslateAsync(request, ct).ConfigureAwait(false))
            yield return chunk;
    }
}
