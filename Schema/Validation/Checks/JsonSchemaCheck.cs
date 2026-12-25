// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using NJsonSchema.Validation;
using Schema.Domain;
using Schema.Domain.Settings;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Validation.Checks;

/// <summary>
/// The final `--Validate` check: structural + custom-property governance over every package JSON
/// file, plus staleness detection for whichever <c>.json-schemas/{type}.{platform}.schema</c>
/// files happen to be committed. The domain model is the authority, not the committed artifact —
/// the committed files are a convenience for editor tooling and are optional here.
/// <para>
/// For each type, a fresh schema is regenerated in memory via
/// <see cref="SchemaGenerator.GenerateSchema(Type, Func{Type, Type})"/>. When a committed schema
/// exists and parses, it is compared against the fresh one (after re-merging the committed file's
/// hand-authored <c>Extensions</c> fragments back in via
/// <see cref="SchemaGenerator.MergeExtensionsDefinition"/>) with
/// <see cref="JToken.DeepEquals(JToken, JToken)"/>. A mismatch means the domain model moved on
/// since <c>--WriteSchemasOnly</c> was last run — <c>SS-STALE-001</c> — but structural validation
/// still RUNS for that type, against the merged schema. A stale file is out of date, not
/// meaningless: the governance authored into it is still what the author asked for, so skipping the
/// type would quietly stop enforcing it while reporting only the staleness.
/// <para>
/// A committed schema that cannot be PARSED is different, and is reported as <c>SS-STALE-002</c>:
/// there is no fragment to recover from an unreadable file, so that type falls back to the freshly
/// generated schema and whatever governance the file carried is not enforced on that run — which is
/// why the finding says so outright rather than only naming the file.
/// </para>
/// <para>
/// When no committed schema is present at all (missing directory or missing file), there is nothing
/// to compare — no staleness finding — and structural validation runs directly against the freshly
/// generated schema.
/// </para>
/// <para>
/// Structural validation: every package JSON file is validated against its resolved schema (the
/// committed one when present and current, the freshly generated one otherwise) via NJsonSchema.
/// <c>additionalProperties: false</c> catches misnamed/misplaced properties, <c>required</c>
/// catches missing ones, and any hand-authored governance on custom <c>Extensions</c> properties
/// (an authored <c>enum</c>/<c>required</c> fragment) is enforced automatically whenever the
/// committed file is what's used — a freshly generated schema has no such fragment, so it leaves
/// <c>Extensions</c> unconstrained (<see cref="Schema.Domain.DynamicBase.Extensions"/> maps to an
/// empty/permissive schema), never rejecting legitimate custom content.
/// </para>
/// The file/type/platform mapping uses the public
/// <see cref="Schema.Utility.RepositoryHelper.GetSchemaFileNames(Platform)"/> directly. The
/// domain-type resolution mirrors <c>RepositoryHelper</c>'s private <c>GetTypeForSchemaFile</c> /
/// <c>PlatformElementResolver</c> — duplicated here rather than exposed from <c>Schema/</c>,
/// which this check must not modify.
/// </summary>
public sealed class JsonSchemaCheck : ISchemaCheck
{
    private const string StaleCode = "SS-STALE-001";
    private const string MalformedCommittedCode = "SS-STALE-002";
    private const string NewerCommittedCode = "SS-STALE-003";
    private const string StaleCategory = "Staleness";
    private const string JsonCode = "SS-JSON-001";
    private const string JsonCategory = "JsonSchema";

    private readonly LogHygieneOptions _hygiene;

    // A finding withholds a value under the names the tool's logs mask, the LogHygiene settings included.
    public JsonSchemaCheck(LogHygieneOptions hygiene = null) => _hygiene = hygiene ?? LogHygieneOptions.Default;

    public IEnumerable<Finding> Run(ValidationContext ctx)
    {
        // The schemas are per platform, so without one there is nothing to compare against.
        if (ctx.Platform == Platform.Unknown) return [];
        var dir = ProductDirectoryWrapper.GetFromFactory();
        var file = ProductFileWrapper.GetFromFactory();
        var schemaDir = Path.Combine(ctx.PackagePath, ".json-schemas");

        var findings = new List<Finding>();
        var schemaByType = new Dictionary<string, JsonSchema>(StringComparer.OrdinalIgnoreCase);

        foreach (var fileName in RepositoryHelper.GetSchemaFileNames(ctx.Platform).Concat(RepositoryHelper.GetSettingsSchemaFileNames(ctx.Platform)))
        {
            var typeName = fileName.Split('.')[0];
            var domainType = GetTypeForSchemaFile(fileName, ctx.Platform);
            var freshGenerated = SchemaGenerator.GenerateSchema(domainType, PlatformElementResolver(ctx.Platform), ctx.Platform);

            var schemaPath = Path.Combine(schemaDir, fileName);
            var committed = ReadCommittedSchema(file, schemaPath, findings);

            if (committed == null)
            {
                // Nothing usable is committed for this type — the domain model IS the authority,
                // so validate directly against the freshly generated schema. Nothing to compare,
                // so no staleness finding either.
                schemaByType[typeName] = LoadNJsonSchema(freshGenerated);
                continue;
            }

            var merged = SchemaGenerator.MergeExtensionsDefinition(freshGenerated, committed);

            if (!JToken.DeepEquals(merged, committed))
            {
                var unknown = new List<string>();
                if (Describes(committed, merged, "", unknown) && unknown.Count > 0)
                    findings.Add(new Finding(Severity.Warning, NewerCommittedCode, StaleCategory, schemaPath,
                        $"Committed .json-schemas were written by a newer SchemaSmith: they describe {string.Join(", ", unknown)}, " +
                        "which this version does not know. Do not regenerate with this version -- that would remove them; " +
                        "upgrade to match. Structural validation used this version's model, so a file that uses them is " +
                        "reported, as this version's deploy would refuse it."));
                else
                    findings.Add(new Finding(Severity.Error, StaleCode, StaleCategory, schemaPath,
                        $"Committed .json-schemas are stale — regenerate them with SchemaTongs --WriteSchemasOnly. " +
                        $"Structural validation used the current model merged with this file's authored " +
                        $"custom-property governance."));

                // A STALE FILE IS STILL A VALID GOVERNANCE SOURCE, even though it is not a valid
                // structural one. `merged` is the CURRENT model carrying the Extensions fragment
                // recovered from the committed file, so validating against it enforces the user's own
                // required/enum rules while judging structure by the model that actually ships.
                //
                // This type used to be skipped entirely, to avoid misleading findings from a stale
                // schema. That reasoning does not apply to `merged`: the structure here is the current
                // model, not the stale file. The cost is that a package authored against the OLD model
                // can now surface findings that were previously suppressed -- which is the honest
                // report, since those files really are invalid against what will be deployed.
                schemaByType[typeName] = LoadNJsonSchema(merged);
                continue;
            }

            schemaByType[typeName] = LoadNJsonSchema(committed);
        }

        if (schemaByType.Count == 0) return findings;

        var jsonFiles = dir.GetFiles(ctx.PackagePath, "*.json", SearchOption.AllDirectories)
            .Where(f => !IsUnderJsonSchemasDir(f))
            .ToList();

        foreach (var jsonFile in jsonFiles)
        {
            var typeName = MapFileToType(ctx.PackagePath, jsonFile);
            if (typeName == null) continue;
            if (!schemaByType.TryGetValue(typeName, out var schema)) continue;

            var text = SafeReadText(file, jsonFile);
            if (text == null) continue;

            foreach (var message in Messages(SafeValidate(schema, text)))
                findings.Add(new Finding(Severity.Error, JsonCode, JsonCategory, jsonFile, message));
        }

        return findings;
    }

    // Returns null (nothing usable committed) for both a missing file and a file that fails to
    // parse — the malformed case additionally records a finding, since an unparseable committed
    // schema is a broken artifact worth surfacing, not a silent skip.
    //
    // THE MESSAGE NAMES THE GOVERNANCE CONSEQUENCE, not just the malformed file. A freshly
    // generated schema carries no hand-authored Extensions fragment, so falling back to one
    // silently stops enforcing any required/enum rule the user wrote onto a custom property —
    // and the failure is DIRECTIONAL: validation still passes, so the user's own governance rule
    // reads as satisfied when it was never evaluated. "Your schema is malformed" is not the
    // consequence a reader would act on; "your governance did not run" is. Stated
    // unconditionally because an unparseable file cannot be inspected for whether it carried a
    // fragment — the sentence is true either way, and a false reassurance would be worse than a
    // redundant warning.
    private static JObject ReadCommittedSchema(IFile file, string schemaPath, List<Finding> findings)
    {
        if (!file.Exists(schemaPath)) return null;

        try
        {
            return JsonText.ParseObject(file.ReadAllText(schemaPath));
        }
        catch
        {
            findings.Add(new Finding(Severity.Error, MalformedCommittedCode, StaleCategory, schemaPath,
                $"Committed .json-schemas file is malformed — validated against a freshly generated schema instead, " +
                $"so any custom-property governance authored in this file (Extensions required/enum rules) was NOT applied this run. " +
                $"Regenerate it with SchemaTongs --WriteSchemasOnly."));
            return null;
        }
    }

    private static JsonSchema LoadNJsonSchema(JObject committed) =>
        JsonSchema.FromJsonAsync(WithEnforceableRequiredUnless(committed).ToString()).GetAwaiter().GetResult();

    private const string RequiredUnlessMarker = "x-requiredUnless";

    // The generator states "P is required unless U is true" as allOf/if/else, which editors understand and NJsonSchema
    // does not evaluate -- so the rule was never applied. Each such entry is replaced, in this in-memory copy only, by
    // the same rule as anyOf (P present, or U true), marked so a failure is reported as the one missing property.
    private static JObject WithEnforceableRequiredUnless(JObject schema)
    {
        var copy = (JObject)schema.DeepClone();
        foreach (var allOf in copy.Descendants().OfType<JProperty>().Where(p => p.Name == "allOf").Select(p => p.Value).OfType<JArray>().ToList())
            for (var i = 0; i < allOf.Count; i++)
            {
                if (allOf[i] is not JObject entry || entry["else"]?["required"] is not JArray { Count: 1 } elseRequired
                    || entry["if"]?["required"] is not JArray { Count: 1 } ifRequired) continue;
                var property = (string)elseRequired[0];
                var unless = (string)ifRequired[0];
                if (entry["if"]?["properties"]?[unless]?["const"] is not JValue { Type: JTokenType.Boolean } flag || !(bool)flag) continue;
                allOf[i] = new JObject
                {
                    [RequiredUnlessMarker] = new JArray(property, unless),
                    ["anyOf"] = new JArray(
                        new JObject { ["required"] = new JArray(property) },
                        new JObject { ["properties"] = new JObject { [unless] = new JObject { ["enum"] = new JArray(true) } },
                                      ["required"] = new JArray(unless) })
                };
            }
        return copy;
    }

    private static ICollection<ValidationError> SafeValidate(JsonSchema schema, string jsonText)
    {
        try
        {
            return schema.Validate(jsonText);
        }
        catch
        {
            // Malformed package JSON is TokenCheck/package-load's concern, not this one — skip
            // rather than crash the whole --Validate run over one bad file.
            return Array.Empty<ValidationError>();
        }
    }

    private static string SafeReadText(IFile file, string path)
    {
        try
        {
            return file.Exists(path) ? file.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    // NJsonSchema wraps every nested object/array violation in a ChildSchemaValidationError whose
    // Errors dictionary holds the real per-property leaf errors — Kind/Property/Path only carry
    // useful information at the leaf, so descend until one is reached. An anyOf/oneOf is the exception: its dictionary
    // holds each alternative's errors, and reporting them all reads as if every alternative's rules applied at once.
    private IEnumerable<string> Messages(IEnumerable<ValidationError> errors)
    {
        foreach (var error in errors)
        {
            if (error.Kind == ValidationErrorKind.NotAnyOf && RequiredUnless(error) != null)
                yield return RenderMessage(error);
            else if (error is ChildSchemaValidationError { Kind: ValidationErrorKind.NotAnyOf or ValidationErrorKind.NotOneOf } choice)
                foreach (var message in ChoiceMessages(choice))
                    yield return message;
            else if (error is ChildSchemaValidationError child)
                foreach (var message in Messages(child.Errors.Values.SelectMany(v => v)))
                    yield return message;
            else
                yield return RenderMessage(error);
        }
    }

    // The alternative whose type fits the value is the one the author meant (an object DataDelivery is the object form,
    // not a failed list), so its errors are the ones to report. When no alternative or several fit, no single
    // alternative's rules can be named as the ones broken, so the value is reported against the set. An alternative
    // that declares no type (an enum, a const, bounds alone) is not one the value's type can pick.
    private IEnumerable<string> ChoiceMessages(ChildSchemaValidationError choice)
    {
        var alternatives = choice.Errors.ToList();
        var subject = Subject(choice);
        if (choice.Kind == ValidationErrorKind.NotOneOf && alternatives.Count(a => a.Value.Count == 0) > 1)
            return [$"{subject} matches more than one of the {Count(alternatives.Count)} forms allowed there; it must match exactly one"];

        var fitting = alternatives.Where(a => a.Value.Count > 0 && Fits(a.Key.ActualSchema.Type, choice.Token)).ToList();
        if (fitting.Count == 1) return Messages(fitting[0].Value);

        var found = Found(choice.Token, SecretName(choice));
        if (fitting.Count == 0 && alternatives.All(a => a.Key.ActualSchema.Type != JsonObjectType.None))
            return [$"{subject} is {found}; it must be {TypeList(alternatives.SelectMany(a => TypeFlags(a.Key.ActualSchema.Type)))}"];
        return [$"{subject} is {found}, which matches none of the {Count(alternatives.Count)} forms allowed there"];
    }

    private static bool Fits(JsonObjectType type, JToken token) => type != JsonObjectType.None && token?.Type switch
    {
        JTokenType.String => type.HasFlag(JsonObjectType.String),
        JTokenType.Integer => type.HasFlag(JsonObjectType.Integer) || type.HasFlag(JsonObjectType.Number),
        JTokenType.Float => type.HasFlag(JsonObjectType.Number),
        JTokenType.Boolean => type.HasFlag(JsonObjectType.Boolean),
        JTokenType.Null => type.HasFlag(JsonObjectType.Null),
        JTokenType.Object => type.HasFlag(JsonObjectType.Object),
        JTokenType.Array => type.HasFlag(JsonObjectType.Array),
        _ => false
    };

    // The keys an authored Extensions fragment requires, read from the object schema that reported Extensions missing.
    private static string[] KeysRequiredInExtensions(ValidationError error) =>
        error.Schema?.ActualSchema?.Properties is { } properties && properties.TryGetValue("Extensions", out var extensions)
            ? extensions.ActualSchema.RequiredProperties.ToArray()
            : null;

    private static string[] RequiredUnless(ValidationError error) =>
        error.Schema?.ExtensionData != null && error.Schema.ExtensionData.TryGetValue(RequiredUnlessMarker, out var names)
            ? (names as IEnumerable<object>)?.Select(n => n?.ToString()).ToArray()
            : null;

    private string RenderMessage(ValidationError error)
    {
        if (RequiredUnless(error) is [var property, var unless])
            return $"missing required property '{property}' at {error.Path} (required unless {unless} is true)";

        if (error.Kind == ValidationErrorKind.PropertyRequired && error.Property == "Extensions" && KeysRequiredInExtensions(error) is { Length: > 0 } keys)
            return $"missing required property 'Extensions' at {error.Path}: the package's schema requires {string.Join(", ", keys)} in it";

        var token = error.Token;
        var secret = SecretName(error);
        var subject = Subject(error);
        var found = Found(token, secret);
        if (error.Schema?.ActualSchema is { } schema && AgainstSchema(error.Kind, schema, token, secret, subject, found) is { } message) return message;
        return error.Kind switch
        {
            ValidationErrorKind.NoAdditionalPropertiesAllowed => $"unexpected property '{error.Property}' at {error.Path}",
            ValidationErrorKind.PropertyRequired => $"missing required property '{error.Property}' at {error.Path}",
            ValidationErrorKind.NotInEnumeration => $"value for '{error.Property}' not in allowed enumeration at {error.Path}",

            ValidationErrorKind.StringExpected => $"{subject} is {found}; it must be {TypeWords(JsonObjectType.String)}",
            ValidationErrorKind.NumberExpected => $"{subject} is {found}; it must be {TypeWords(JsonObjectType.Number)}",
            ValidationErrorKind.IntegerExpected => $"{subject} is {found}; it must be {TypeWords(JsonObjectType.Integer)}",
            ValidationErrorKind.BooleanExpected => $"{subject} is {found}; it must be {TypeWords(JsonObjectType.Boolean)}",
            ValidationErrorKind.ObjectExpected => $"{subject} is {found}; it must be {TypeWords(JsonObjectType.Object)}",
            ValidationErrorKind.ArrayExpected => $"{subject} is {found}; it must be {TypeWords(JsonObjectType.Array)}",
            ValidationErrorKind.NullExpected => $"{subject} is {found}; it must be {TypeWords(JsonObjectType.Null)}",

            ValidationErrorKind.DateTimeExpected => $"{subject} is {found}; it must be a date and time, such as 2026-12-31T23:59:00Z",
            ValidationErrorKind.DateExpected => $"{subject} is {found}; it must be a date, such as 2026-12-31",
            ValidationErrorKind.TimeExpected => $"{subject} is {found}; it must be a time of day, such as 23:59:00",
            ValidationErrorKind.TimeSpanExpected => $"{subject} is {found}; it must be a duration, such as 01:30:00",
            ValidationErrorKind.UriExpected => $"{subject} is {found}; it must be a URI",
            ValidationErrorKind.IpV4Expected => $"{subject} is {found}; it must be an IPv4 address",
            ValidationErrorKind.IpV6Expected => $"{subject} is {found}; it must be an IPv6 address",
            ValidationErrorKind.GuidExpected or ValidationErrorKind.UuidExpected =>
                $"{subject} is {found}; it must be a GUID, such as 0f8fad5b-d9cb-469f-a165-70867728950e",
            ValidationErrorKind.EmailExpected => $"{subject} is {found}; it must be an email address",
            ValidationErrorKind.HostnameExpected => $"{subject} is {found}; it must be a host name",
            ValidationErrorKind.Base64Expected => $"{subject} is {found}; it must be base64-encoded text",

            ValidationErrorKind.IntegerTooBig => $"{subject} is {found}, a number too large to check against the schema's limits",
            ValidationErrorKind.ItemsNotUnique => $"{subject} is {found} with an item repeated; every item must be different",
            ValidationErrorKind.ExcludedSchemaValidates => $"{subject} is {found}, which the package's schema rules out there",
            _ => $"{subject} is {found}, which the package's schema does not allow there"
        };
    }

    // The kinds whose requirement is read from the schema that refused the value: its types, pattern, bounds or sizes.
    private static string AgainstSchema(ValidationErrorKind kind, JsonSchema schema, JToken token, string secret, string subject, string found) => kind switch
    {
        ValidationErrorKind.NoTypeValidates => $"{subject} is {found}; it must be {TypeList(TypeFlags(schema.Type))}",
        ValidationErrorKind.PatternMismatch when schema.Pattern is { } pattern => $"{subject} is {found}; {PatternRequirement(pattern)}",
        ValidationErrorKind.NumberTooSmall => $"{subject} is {found}; it must be {LowerBound(schema, token)}",
        ValidationErrorKind.NumberTooBig => $"{subject} is {found}; it must be {UpperBound(schema, token)}",
        ValidationErrorKind.NumberNotMultipleOf or ValidationErrorKind.IntegerNotMultipleOf when schema.MultipleOf is { } multiple =>
            $"{subject} is {found}; it must be a multiple of {Number(multiple)}",
        ValidationErrorKind.StringTooShort when schema.MinLength is { } minimum =>
            $"{subject} is {Found(token, secret, withLength: true)}; it must be at least {Count(minimum, "character")}",
        ValidationErrorKind.StringTooLong when schema.MaxLength is { } maximum =>
            $"{subject} is {Found(token, secret, withLength: true)}; it can be at most {Count(maximum, "character")}",
        ValidationErrorKind.TooFewItems => $"{subject} is {found}; it must hold at least {Count(schema.MinItems, "item")}",
        ValidationErrorKind.TooManyItems => $"{subject} is {found}; it can hold at most {Count(schema.MaxItems, "item")}",
        ValidationErrorKind.TooManyItemsInTuple => $"{subject} is {found}; it can hold at most {Count(schema.Items.Count, "item")}",
        ValidationErrorKind.TooFewProperties => $"{subject} is {Properties(token)}; it must have at least {Count(schema.MinProperties, "property", "properties")}",
        ValidationErrorKind.TooManyProperties => $"{subject} is {Properties(token)}; it can have at most {Count(schema.MaxProperties, "property", "properties")}",
        _ => null
    };

    private const int ShownCharacters = 60;

    private static string Subject(ValidationError error) =>
        Name(error) is { Length: > 0 } name ? $"'{name}' at {error.Path}" : $"the value at {error.Path}";

    private static string Name(ValidationError error) =>
        !string.IsNullOrEmpty(error.Property) ? error.Property : PathNames(error.Path).LastOrDefault();

    // "#/Columns[0].Extensions.ApiToken" -> Columns, Extensions, ApiToken.
    private static IEnumerable<string> PathNames(string path) =>
        (path ?? "").TrimStart('#').TrimStart('/').Split('.', '/')
            .Select(WithoutIndexes)
            .Where(segment => segment.Length > 0);

    private static string WithoutIndexes(string segment)
    {
        var end = segment.Length;
        while (end > 0 && segment[end - 1] == ']')
        {
            var open = segment.LastIndexOf('[', end - 1);
            if (open < 0 || open + 1 == end - 1 || !segment[(open + 1)..(end - 1)].All(char.IsAsciiDigit)) break;
            end = open;
        }
        return segment[..end];
    }

    // The value is withheld when its own name, or the name of anything that holds it, is one the log masking treats as a
    // secret: everything under a "Credentials" object is as secret as the object.
    private string SecretName(ValidationError error)
    {
        var names = PathNames(error.Path).ToList();
        if (!string.IsNullOrEmpty(error.Property) && (names.Count == 0 || names[^1] != error.Property)) names.Add(error.Property);
        return names.LastOrDefault(name => LogScrubber.ShouldScrubName(name, _hygiene));
    }

    private static string Found(JToken token, string secret, bool withLength = false)
    {
        if (token is JProperty property) token = property.Value;
        if (token is null) return "a value";
        if (token is JObject) return "an object";
        if (token is JArray array) return $"a list of {Count(array.Count, "item")}";
        if (secret != null)
        {
            var length = withLength && token.Type == JTokenType.String ? $" {Count(Characters((string)token), "character")} long" : "";
            return $"a value{length} that is not shown, since '{secret}' can name a secret";
        }
        return token.Type switch
        {
            JTokenType.String => Quoted(LogScrubber.ScrubConnectionStringSubfields((string)token), Characters((string)token), withLength),
            JTokenType.Integer or JTokenType.Float => $"the number {token.ToString(Newtonsoft.Json.Formatting.None)}",
            JTokenType.Boolean => (bool)token ? "true" : "false",
            JTokenType.Null => "null",
            _ => "a value"
        };
    }

    // Quoted as JSON, so a line break or a control character cannot break the line the message is written on. The
    // length is the value's own, counted as the validator counts it.
    private static string Quoted(string text, int length, bool withLength)
    {
        var shown = text.Length <= ShownCharacters ? text : text[..(char.IsHighSurrogate(text[ShownCharacters - 1]) ? ShownCharacters - 1 : ShownCharacters)];
        var quoted = $"the text {Newtonsoft.Json.JsonConvert.ToString(shown)}{(shown.Length < text.Length ? "..." : "")}";
        return withLength || shown.Length < text.Length ? $"{quoted} ({Count(length, "character")})" : quoted;
    }

    // NJsonSchema measures minLength/maxLength in UTF-16 units (an emoji is two), so the message counts the same way.
    private static int Characters(string text) => text.Length;

    private static string Properties(JToken token) =>
        token is JObject o ? $"an object with {Count(o.Count, "property", "properties")}" : Found(token, null);

    private static IEnumerable<JsonObjectType> TypeFlags(JsonObjectType type) =>
        new[] { JsonObjectType.String, JsonObjectType.Integer, JsonObjectType.Number, JsonObjectType.Boolean, JsonObjectType.Object, JsonObjectType.Array, JsonObjectType.Null }
            .Where(flag => type.HasFlag(flag));

    private static string TypeList(IEnumerable<JsonObjectType> types)
    {
        var distinct = types.Distinct().ToList();
        if (distinct.Contains(JsonObjectType.Number)) distinct.Remove(JsonObjectType.Integer);
        return Either(distinct.Select(TypeWords).ToList());
    }

    private static string TypeWords(JsonObjectType type) => type switch
    {
        JsonObjectType.String => "text",
        JsonObjectType.Integer => "a whole number",
        JsonObjectType.Number => "a number",
        JsonObjectType.Boolean => "true or false",
        JsonObjectType.Object => "an object",
        JsonObjectType.Array => "a list",
        JsonObjectType.Null => "null",
        _ => "a value of another kind"
    };

    private static string Either(IReadOnlyList<string> choices) => choices.Count switch
    {
        0 => "a value of another kind",
        1 => choices[0],
        _ => $"{string.Join(", ", choices.Take(choices.Count - 1))} or {choices[^1]}"
    };

    private static string LowerBound(JsonSchema schema, JToken token)
    {
        var inclusive = schema.IsExclusiveMinimum ? null : schema.Minimum;
        var exclusive = schema.ExclusiveMinimum ?? (schema.IsExclusiveMinimum ? schema.Minimum : null);
        var value = NumberIn(token);
        if (inclusive is { } atLeast && (exclusive == null || value == null || value < (double)atLeast)) return $"at least {Number(atLeast)}";
        return exclusive is { } above ? $"greater than {Number(above)}" : "larger";
    }

    private static string UpperBound(JsonSchema schema, JToken token)
    {
        var inclusive = schema.IsExclusiveMaximum ? null : schema.Maximum;
        var exclusive = schema.ExclusiveMaximum ?? (schema.IsExclusiveMaximum ? schema.Maximum : null);
        var value = NumberIn(token);
        if (inclusive is { } atMost && (exclusive == null || value == null || value > (double)atMost)) return $"at most {Number(atMost)}";
        return exclusive is { } below ? $"less than {Number(below)}" : "smaller";
    }

    private static double? NumberIn(JToken token) =>
        token is JValue { Type: JTokenType.Integer or JTokenType.Float } number ? number.Value<double>() : null;

    // G29 drops the trailing zeros a decimal keeps from the schema: a generated "maximum": 100.0 reads as 100.
    private static string Number(decimal value) => value.ToString("G29", System.Globalization.CultureInfo.InvariantCulture);

    private static string Count(int count, string one, string many = null) =>
        $"{count.ToString(System.Globalization.CultureInfo.InvariantCulture)} {(count == 1 ? one : many ?? one + "s")}";

    private static string Count(int count) => count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private const int ListedValues = 25;

    // A generated value list (^(?:A|B|C)$, with [Aa] for a letter accepted in any case) names its values; any other
    // pattern can only be quoted.
    private static string PatternRequirement(string pattern)
    {
        if (ValueList(pattern) is not { } list) return $"it must match the pattern {LogScrubber.ScrubConnectionStringSubfields(pattern)}";
        var values = list.Values.Where(v => v.Length > 0).ToList();
        var shown = string.Join(", ", values.Take(ListedValues)) + (values.Count > ListedValues ? $", and {Count(values.Count - ListedValues)} more" : "");
        var empty = list.Values.Contains("") ? ", or empty" : "";
        return $"it must be {(values.Count == 1 ? shown : $"one of {shown}")}{(list.AnyCase ? " (any letter case)" : "")}{empty}";
    }

    private static (List<string> Values, bool AnyCase)? ValueList(string pattern)
    {
        if (SplitAlternatives(pattern) is not { } raw) return null;
        var values = new List<string>();
        bool anyCase = false, exactCase = false;
        foreach (var alternative in raw)
        {
            if (Value(alternative) is not { } value || Display(alternative) is not { } shown) return null;
            anyCase |= value.AnyCase;
            exactCase |= !value.AnyCase && value.Text.Any(char.IsLetter);
            values.Add(shown);
        }
        return anyCase && exactCase ? null : (values, anyCase);
    }

    // The value as written in the documentation: a [Aa] class shows its first letter, an escape the character escaped.
    // Anything else a regular expression can say (a class, a quantifier, a wildcard) means this is not a value list.
    private static string Display(string alternative)
    {
        var text = new System.Text.StringBuilder();
        for (var k = 0; k < alternative.Length; k++)
        {
            var c = alternative[k];
            if (c == '[' && k + 3 < alternative.Length && alternative[k + 3] == ']' && char.IsLetter(alternative[k + 1])
                && alternative[k + 1] != alternative[k + 2] && char.ToLowerInvariant(alternative[k + 1]) == char.ToLowerInvariant(alternative[k + 2]))
            {
                text.Append(alternative[k + 1]);
                k += 3;
            }
            else if (c == '\\' && k + 1 < alternative.Length && !char.IsLetterOrDigit(alternative[k + 1])) text.Append(alternative[++k]);
            else if (".*+?()[]{}^$|\\".Contains(c)) return null;
            else text.Append(c);
        }
        return text.ToString();
    }

    // Whether `committed` holds everything `current` does, collecting what it holds beyond that (#560): a newer
    // SchemaSmith's file, rather than an out-of-date one. A newer release adds properties, adds values to an enum-like
    // pattern, adds members to a oneOf, and rewords descriptions; none of that is a difference. A required list moves
    // both ways between releases (2.8 made the MySQL partition Expression optional), so it decides nothing.
    private static bool Describes(JToken committed, JToken current, string path, List<string> unknown)
    {
        switch (current)
        {
            case JObject currentObject when committed is JObject committedObject:
                foreach (var property in currentObject.Properties())
                {
                    if (property.Name is "description" or "required") continue;
                    if (committedObject[property.Name] is not { } inCommitted) return false;
                    if (property.Name == "pattern" && property.Value.Type == JTokenType.String && inCommitted.Type == JTokenType.String)
                    {
                        if (!PatternCovers((string)inCommitted, (string)property.Value, path, unknown)) return false;
                        continue;
                    }
                    if (!Describes(inCommitted, property.Value, Join(path, property.Name), unknown)) return false;
                }
                foreach (var property in committedObject.Properties().Where(p => p.Name is not ("description" or "required") && currentObject[p.Name] == null))
                    unknown.Add(Join(path, property.Name));
                return true;
            case JArray currentArray when committed is JArray committedArray:
                // Each element this version generates must be held by a distinct element of the committed array.
                var matched = new HashSet<int>();
                foreach (var element in currentArray)
                {
                    var match = Enumerable.Range(0, committedArray.Count)
                        .FirstOrDefault(k => !matched.Contains(k) && Describes(committedArray[k], element, path, []), -1);
                    if (match < 0) return false;
                    matched.Add(match);
                    Describes(committedArray[match], element, path, unknown);
                }
                unknown.AddRange(Enumerable.Range(0, committedArray.Count).Where(k => !matched.Contains(k))
                    .Select(k => $"{path} {committedArray[k].ToString(Newtonsoft.Json.Formatting.None)}"));
                return true;
            default:
                return JToken.DeepEquals(committed, current);
        }
    }

    // An enum-like value list is generated as ^(?:A|B|C)$, case-insensitive ones with [Aa] classes. The committed pattern
    // covers this version's when it accepts every alternative this one does; a value it accepts in any case covers the
    // same value accepted only as spelled, since a later release may make an existing value case-insensitive.
    private static bool PatternCovers(string committed, string current, string path, List<string> unknown)
    {
        if (committed == current) return true;
        var committedAlternatives = Alternatives(committed);
        var currentAlternatives = Alternatives(current);
        if (committedAlternatives == null || currentAlternatives == null) return false;
        var used = new HashSet<Alternative>();
        foreach (var alternative in currentAlternatives)
        {
            var anyCase = alternative with { Text = alternative.Text.ToLowerInvariant(), AnyCase = true };
            if (committedAlternatives.Contains(alternative)) used.Add(alternative);
            else if (committedAlternatives.Contains(anyCase))
            {
                used.Add(anyCase);
                if (!currentAlternatives.Contains(anyCase)) unknown.Add($"{path} '{alternative.Text}' in any case");
            }
            else return false;
        }
        unknown.AddRange(committedAlternatives.Where(a => !used.Contains(a)).Select(a => $"{path} '{a.Text}'"));
        return true;
    }

    /// <summary>Test seam: whether a schema an older release generated (<paramref name="older"/>) is held by one a
    /// newer release wrote, and what the newer one adds, without a binary of either release.</summary>
    internal static bool DescribesForTest(JToken newer, JToken older, List<string> unknown) => Describes(newer, older, "", unknown);

    private readonly record struct Alternative(string Text, bool AnyCase);

    // Each alternative as the value it matches: a letter written [Aa] is that letter in any case, and an escaped
    // character is the character itself (a space reads the same plain or as "\ "). An alternative that folds some letters
    // and not others is no generated shape, so the pattern is not read as a value list at all.
    // Before 2026.12 the foreign-key actions were written ^(A|B)?$: the same list, plus the empty string.
    private static HashSet<Alternative> Alternatives(string pattern)
    {
        if (SplitAlternatives(pattern) is not { } raw) return null;
        var alternatives = new HashSet<Alternative>();
        foreach (var text in raw)
        {
            if (Value(text) is not { } alternative) return null;
            alternatives.Add(alternative);
        }
        return alternatives;
    }

    // The alternatives of ^(?:A|B)$ or ^(A|B)?$ as written, the second form's empty string included.
    private static List<string> SplitAlternatives(string pattern)
    {
        var opening = pattern.StartsWith("^(?:", StringComparison.Ordinal) ? 4 : pattern.StartsWith("^(", StringComparison.Ordinal) ? 2 : -1;
        var optional = pattern.EndsWith(")?$", StringComparison.Ordinal);
        if (opening < 0 || (!optional && !pattern.EndsWith(")$", StringComparison.Ordinal))) return null;
        var body = pattern[opening..^(optional ? 3 : 2)];
        var alternatives = new List<string>();
        if (optional) alternatives.Add("");
        var depth = 0;
        var start = 0;
        for (var k = 0; k <= body.Length; k++)
        {
            if (k < body.Length && body[k] == '\\') k++;
            else if (k < body.Length && body[k] == '(') depth++;
            else if (k < body.Length && body[k] == ')') depth--;
            else if (k == body.Length || (body[k] == '|' && depth == 0))
            {
                alternatives.Add(body[start..k]);
                start = k + 1;
            }
        }
        return alternatives;
    }

    private static Alternative? Value(string alternative)
    {
        var text = new System.Text.StringBuilder();
        bool folded = false, spelled = false;
        for (var k = 0; k < alternative.Length; k++)
        {
            var c = alternative[k];
            if (c == '[' && k + 3 < alternative.Length && alternative[k + 3] == ']' && char.IsLetter(alternative[k + 1])
                && alternative[k + 1] != alternative[k + 2] && char.ToLowerInvariant(alternative[k + 1]) == char.ToLowerInvariant(alternative[k + 2]))
            {
                text.Append(char.ToLowerInvariant(alternative[k + 1]));
                folded = true;
                k += 3;
            }
            else if (c == '\\' && k + 1 < alternative.Length) text.Append(alternative[++k]);
            else
            {
                if (char.IsLetter(c)) spelled = true;
                text.Append(c);
            }
        }
        return folded && spelled ? null : new Alternative(text.ToString(), folded);
    }

    // The schema keywords between property names carry no meaning for a reader: Columns.items.AnsiPadding, not
    // properties.Columns.items.properties.AnsiPadding.
    private static string Join(string path, string name) =>
        name == "properties" ? path : string.IsNullOrEmpty(path) ? name : $"{path}.{name}";

    private static bool IsUnderJsonSchemasDir(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.Equals(".json-schemas", StringComparison.OrdinalIgnoreCase));

    // Package JSON files map to a schema type by file name / containing folder, mirroring the
    // on-disk layout Template.Load itself reads (Schema/Domain/Template.cs: LoadTables reads
    // "Tables", LoadIndexedViews reads "Indexed Views", LoadMaterializedViews reads
    // "Materialized Views" — note the spaces, unlike the compact .schema file name segments).
    // Directory context takes precedence over file name: a file under a component folder is
    // classified by that folder even if it happens to be named Product.json/Template.json (e.g.
    // MySQL's schema-less <table>.json layout can produce Tables/Product.json for a table
    // literally named "Product") — otherwise it would be misread as the manifest.
    // The NEAREST component folder between the package root and the file decides, so a subfolder that organises tables
    // (Tables/Core/product.json) is still read as tables (#563). Folders above the package root never count.
    private static readonly (string Folder, string Type)[] ComponentFolders =
    [
        ("Tables", "tables"), ("Indexed Views", "indexedviews"), ("Materialized Views", "materializedviews"),
        ("Events", "events"), ("Domain Types", "domaintypes"), ("Enum Types", "enumtypes"), ("Sequences", "sequences"),
    ];

    internal static string MapFileToType(string packagePath, string jsonFilePath)
    {
        var folders = Path.GetRelativePath(packagePath, Path.GetDirectoryName(jsonFilePath) ?? "")
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var folder in folders.Reverse())
        {
            var match = ComponentFolders.FirstOrDefault(c => c.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase));
            if (match.Type != null) return match.Type;
        }

        var fileName = Path.GetFileName(jsonFilePath);
        if (fileName.Equals("Product.json", StringComparison.OrdinalIgnoreCase)) return "products";
        if (fileName.Equals("Template.json", StringComparison.OrdinalIgnoreCase)) return "templates";
        if (fileName.Equals(SettingsFile.ServerFileName, StringComparison.OrdinalIgnoreCase)) return "serversettings";
        if (fileName.Equals(SettingsFile.DatabaseFileName, StringComparison.OrdinalIgnoreCase)) return "databasesettings";
        return null;
    }

    // ---- Everything below mirrors Schema/Utility/RepositoryHelper.cs's private mapping.
    // Duplicated rather than exposed: SchemaQuench must not reference Schema's private members,
    // and this check must not modify Schema/. Keep these in lockstep with RepositoryHelper if the
    // domain model's platform-subclass or schema-file-naming scheme ever changes. ----

    // internal, not private: SchemaFileMappingParityTests pins this in lockstep with RepositoryHelper's
    // twin, because the two drifting silently is exactly how events/enumtypes/sequences shipped a broken
    // --Validate on this branch -- the full gate was the only thing that caught it.
    internal static Type GetTypeForSchemaFile(string fileName, Platform platform)
    {
        var objectPart = fileName.Split('.')[0];

        // MariaDB before the base-platform fold, exactly as RepositoryHelper does it: GetBasePlatform()
        // maps MariaDb to MySQL, which is right for every shared shape but would hand MariaDB the MySQL
        // table schema and lose the MariaDB-only properties MariaDbTable exists to carry. Without this the
        // freshly generated schema omits IsSystemVersioned/Periods/Encrypted/PageCompressed while the
        // committed file (generated by RepositoryHelper from MariaDbTable) has them, so DeepEquals never
        // matches and every MariaDB package reports a false SS-STALE-001 that no regeneration can clear.
        if (objectPart == "tables" && platform == Platform.MariaDb) return typeof(MariaDbTable);
        if (objectPart == "sequences" && platform == Platform.MariaDb) return typeof(MariaDbSequence);

        return (objectPart, platform.GetBasePlatform()) switch
        {
            ("products", _) => typeof(Product),
            ("serversettings", _) or ("databasesettings", _) => typeof(SettingsFile),
            ("templates", Platform.SqlServer) => typeof(SqlServerTemplate),
            ("templates", Platform.PostgreSQL) => typeof(PostgreSqlTemplate),
            ("templates", Platform.MySQL) => typeof(MySqlTemplate),
            ("tables", Platform.SqlServer) => typeof(SqlServerTable),
            ("tables", Platform.PostgreSQL) => typeof(PostgreSqlTable),
            ("tables", Platform.MySQL) => typeof(MySqlTable),
            ("indexedviews", Platform.SqlServer) => typeof(SqlServerIndexedView),
            ("materializedviews", Platform.PostgreSQL) => typeof(PostgreSqlMaterializedView),
            ("events", Platform.MySQL) => typeof(MySqlEvent),
            ("domaintypes", Platform.PostgreSQL) => typeof(PostgreSqlDomainType),
            ("enumtypes", Platform.PostgreSQL) => typeof(PostgreSqlEnumType),
            ("sequences", Platform.PostgreSQL) => typeof(PostgreSqlSequence),
            ("sequences", Platform.SqlServer) => typeof(SqlServerSequence),
            _ => throw new ArgumentException($"Unknown schema file mapping: {fileName} for platform {platform}")
        };
    }

    private static Func<Type, Type> PlatformElementResolver(Platform platform) => t =>
        t == typeof(Column) ? PlatformDeserializer.GetColumnType(platform)
        : t == typeof(Schema.Domain.Index) ? PlatformDeserializer.GetIndexType(platform)
        : t == typeof(ForeignKey) ? PlatformDeserializer.GetForeignKeyType(platform)
        : t == typeof(CheckConstraint) ? PlatformDeserializer.GetCheckConstraintType(platform)
        : t;
}
