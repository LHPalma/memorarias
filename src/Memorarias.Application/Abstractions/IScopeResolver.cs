using Memorarias.Domain.Scopes;

namespace Memorarias.Application.Abstractions;

/// <summary>Descobre a qual workspace/projeto uma pasta de trabalho pertence.</summary>
public interface IScopeResolver
{
    Scope Resolve(string? workingDirectory);
}
