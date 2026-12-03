// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BIMproxy.Core.Documents;

/// <summary>
/// Opaque document identifiers given to the AI. Derived from the document creation GUID and its path,
/// so two copies of the same model open at once get different ids, and the id never reveals the path.
/// </summary>
public static class DocumentIds
{
    /// <summary>Computes the id of a document.</summary>
    /// <param name="creationGuid">Document creation GUID.</param>
    /// <param name="pathName">Full path of the document; empty for a document never saved.</param>
    /// <param name="title">Document title, used when the document was never saved.</param>
    /// <returns>A 16-character lowercase hexadecimal id.</returns>
    public static string Compute(Guid creationGuid, string? pathName, string? title)
    {
        string location = string.IsNullOrEmpty(pathName) ? "unsaved:" + title : pathName!.ToUpperInvariant();
        string material = creationGuid.ToString("N") + "|" + location;
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(material));
        var builder = new StringBuilder(16);
        for (int i = 0; i < 8; i++)
        {
            builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}
