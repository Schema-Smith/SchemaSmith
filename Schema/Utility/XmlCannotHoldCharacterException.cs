// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;

namespace Schema.Utility;

/// <summary>
/// A row's value holds a character XML 1.0 cannot hold: a control character other than tab, line feed and carriage return,
/// a lone half of a surrogate pair, or U+FFFE / U+FFFF. Each caller says what it means for its own run.
/// </summary>
public sealed class XmlCannotHoldCharacterException(string column, int character)
    : Exception($"column {column} holds a character (0x{character:X4}) that XML cannot hold")
{
    public string Column { get; } = column;

    /// <summary>The UTF-16 code unit.</summary>
    public int Character { get; } = character;
}
