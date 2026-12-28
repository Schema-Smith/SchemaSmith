// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.Delivery;

/// <summary>
/// IMergeScriptTokenConfigurator implementation that writes the ScriptTokens entry a tokenized
/// merge script needs into the template's Template.json. Mirrors DataDeliveryConfiguratorImpl's
/// idempotency shape exactly: change only what differs, write only when changed, log "already up
/// to date" otherwise, so a second extraction over an already-wired package produces zero churn.
/// </summary>
public class MergeScriptTokenConfiguratorImpl : IMergeScriptTokenConfigurator
{
    public static IMergeScriptTokenConfigurator GetFromFactory()
        => FactoryContainer.ResolveOrCreate<IMergeScriptTokenConfigurator, MergeScriptTokenConfiguratorImpl>();

    public void Configure(MergeScriptTokenConfiguratorContext context)
    {
        if (context == null || string.IsNullOrEmpty(context.TokenKey)) return;

        var templateJsonFile = Path.Join(context.TemplateRootPath ?? "", "Template.json");
        var file = FileWrapper.GetFromFactory();
        if (!file.Exists(templateJsonFile))
        {
            context.WarningLog?.Invoke($"    Template.json not found at '{templateJsonFile}'. Skipping token wiring for '{context.TokenKey}'.");
            return;
        }

        var json = file.ReadAllText(templateJsonFile);
        var template = JsonText.ParseObject(json);

        var tokensKey = JsonText.Key(template, "ScriptTokens");
        if (template[tokensKey] is not JObject scriptTokens)
        {
            scriptTokens = new JObject();
            template[tokensKey] = scriptTokens;
        }

        // Template tokens resolve relative to the template directory (not the package root), so the
        // <*File*> path must be template-relative — getting this wrong is the likeliest cause of #390.
        var relativePath = Path.GetRelativePath(context.TemplateRootPath, Path.GetFullPath(context.ContentFilePath)).Replace('\\', '/');
        var newValue = $"{TokenHelper.FileTag}{relativePath}";

        var property = scriptTokens.Property(context.TokenKey) ?? scriptTokens.Property(context.TokenKey, StringComparison.OrdinalIgnoreCase);
        if (property == null)
        {
            scriptTokens[context.TokenKey] = newValue;
            Write();
            return;
        }

        var existing = property.Value.ToString();
        if (existing == newValue && property.Name == context.TokenKey)
        {
            context.ProgressLog?.Invoke($"    ScriptTokens['{context.TokenKey}'] is already up to date.");
            return;
        }

        // A pre-existing value of the shape DataTongs itself writes (a <*File*> token) is safe to
        // refresh. Anything else is a deliberate user override and must not be silently discarded.
        if (!existing.StartsWith(TokenHelper.FileTag, StringComparison.OrdinalIgnoreCase))
        {
            context.WarningLog?.Invoke($"    ScriptTokens['{context.TokenKey}'] is set to '{existing}', not a DataTongs-managed file token. Leaving it unchanged.");
            return;
        }

        RefuseAnotherTablesToken(context, property.Name, existing[TokenHelper.FileTag.Length..].Trim(), relativePath);
        property.Replace(new JProperty(context.TokenKey, newValue));
        Write();

        void Write()
        {
            file.WriteAllText(templateJsonFile, template.ToString(Formatting.Indented));
            context.ProgressLog?.Invoke($"    Updated ScriptTokens['{context.TokenKey}'] to '{newValue}'.");
        }
    }

    // Two tables apart only in case would share one token, and each script would deliver whichever file it names.
    private static void RefuseAnotherTablesToken(MergeScriptTokenConfiguratorContext context, string key, string file, string newFile)
    {
        if (key == context.TokenKey || !FileWrapper.GetFromFactory().Exists(Path.Join(context.TemplateRootPath, file))) return;
        if (string.Equals(file, newFile, StringComparison.OrdinalIgnoreCase) && FileSystemCase.IsIgnoredIn(context.TemplateRootPath)) return;
        throw new RunFailedException($"Template.json already has a script token '{key}' for '{file}', and '{context.TokenKey}' differs from it only in case. Token names are matched " +
                                     "without case, so one template cannot hold both. Set ShouldCast:TokenizeScripts to false for one of the two tables, or remove the token if its table is gone.");
    }
}
