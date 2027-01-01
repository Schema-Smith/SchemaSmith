// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace Schema.Delivery;

/// <summary>
/// Minimal column contract for data delivery. Column nullability determines whether
/// FK columns can be NULLed in pass 1 of two-pass delivery (deferred dependency
/// handling). Implemented by the Column class.
/// </summary>
public interface IDeliverableColumn
{
    string Name { get; }
    bool Nullable { get; }

    /// <summary>The type the package declares, or null where the implementation does not carry it.</summary>
    string DataType => null;

    /// <summary>MySQL and MariaDB: the character set the package declares; null where it declares none.</summary>
    string CharacterSet => null;

    string Collation => null;

    /// <summary>The server fills it, so a delivery leaves it out and ignores a value for it.</summary>
    bool IsFilledByServer => false;
}
