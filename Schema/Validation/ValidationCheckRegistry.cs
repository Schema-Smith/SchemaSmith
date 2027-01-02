// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using Schema.Utility;
using Schema.Validation.Checks;

namespace Schema.Validation;

/// <summary>
/// Source of the checks run by `--Validate`. Slice 1 shipped this empty (the gate only exercised
/// the package-load path, SS-LOAD-001). Real <see cref="ISchemaCheck"/> implementations are
/// appended here as later slices land.
/// </summary>
public static class ValidationCheckRegistry
{
    public static IReadOnlyList<ISchemaCheck> Default(LogHygieneOptions hygiene = null) => new List<ISchemaCheck>
    {
        new DuplicationCheck(),
        new RenameCircleCheck(),
        new CoherenceCheck(),
        new TokenCheck(),
        new CustomPropertyTokenCheck(),
        new GateTokenCheck(),
        new TableFileNameCheck(),
        new DeprecationCheck(),
        new SequenceScriptCheck(),
        new SequenceRangeCheck(),
        new GeneratedScriptCheck(),
        new AlwaysMarkerCheck(),
        new ModuleSyntaxCheck(),
        new DescriptionCheck(),
        new ConstraintAttributeCheck(),
        new SettingsCheck(),
        new DataDeliveryContentCheck(),
        new CrossTenantSchemaCheck(),
        new JsonSchemaCheck(hygiene)
    };
}
