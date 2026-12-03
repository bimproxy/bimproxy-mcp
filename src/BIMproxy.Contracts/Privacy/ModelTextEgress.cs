// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Contracts.Privacy;

/// <summary>Renders a model text as it may leave BIMproxy (alias, mask or clear, depending on class and level).</summary>
public interface IModelTextRenderer
{
    /// <summary>Renders a value for the AI.</summary>
    /// <param name="text">The model text, with its raw value and data class.</param>
    /// <returns>The string to send.</returns>
    string Render(ModelText text);
}

/// <summary>
/// Ambient renderer used by the <see cref="ModelText"/> JSON converter. It is set only by the egress filter
/// while it serializes an outgoing message: serializing model text anywhere else throws (fail-closed).
/// </summary>
public static class ModelTextEgress
{
    [ThreadStatic]
    private static IModelTextRenderer? _current;

    /// <summary>Gets the renderer of the current serialization, or null outside the egress filter.</summary>
    public static IModelTextRenderer? Current => _current;

    /// <summary>Activates a renderer for the current thread until the returned scope is disposed.</summary>
    /// <param name="renderer">The renderer.</param>
    /// <returns>The scope.</returns>
    public static IDisposable Enter(IModelTextRenderer renderer)
    {
        IModelTextRenderer? previous = _current;
        _current = renderer ?? throw new ArgumentNullException(nameof(renderer));
        return new Scope(previous);
    }

    private sealed class Scope : IDisposable
    {
        private readonly IModelTextRenderer? _previous;

        public Scope(IModelTextRenderer? previous)
        {
            _previous = previous;
        }

        public void Dispose() => _current = _previous;
    }
}
