// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Writes;

namespace BIMproxy.Revit.Tools;

/// <summary>
/// Internal host contract allowing a batch step's <see cref="WriteContext{TRequest}"/> to delegate Revit sub-transactions,
/// change tracking, and undo recording into the enclosing batch context.
/// </summary>
internal interface IWriteContextHost
{
    T RunTransaction<T>(string name, Action<Transaction> stepConfigure, Func<T> body);

    void RecordCreatedFromStep(ElementRef element);

    void RecordModifiedFromStep(ElementRef element);

    void RecordChangeFromStep(long elementId, string field, ParameterData? before, ParameterData? after);

    void RecordUndoOperationFromStep(UndoOperation operation);

    void SetActiveStepDocumentChangesSink(Action<IReadOnlyList<long>, IReadOnlyList<long>, IReadOnlyList<long>>? sink);
}
