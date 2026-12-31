// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Schema.Isolators;
using Schema.Utility;
using Schema.Configuration;
using Schema.Domain.Settings;

namespace Schema.Domain
{
    public class Product
    {
        // Declared as a real member for the same reason DynamicBase declares Extensions: every load
        // path runs MissingMemberHandling.Error, so an editor-facing "$schema" key would otherwise
        // make the whole package fail to LOAD rather than merely fail validation. Declaring it here
        // also feeds SchemaGenerator, which reflects over JsonProperty names — so the generated
        // schema lists "$schema" among its properties and additionalProperties:false stops
        // rejecting it. One declaration, all three surfaces; they cannot drift apart.
        [SchemaProperty(Description = "Optional. Relative path to the generated JSON Schema, for editor validation and autocomplete. Ignored at deploy time.")]
        [JsonProperty("$schema", Order = 0, NullValueHandling = NullValueHandling.Ignore)]
        public string SchemaRef { get; set; }

        [SchemaProperty(Required = true)]
        [JsonProperty(Order = 1)]
        public string Name { get; set; } = "";

        // Recommended, not required: SchemaQuench runs it only when it is set
        // (ProductQuench: `if (!string.IsNullOrWhiteSpace(...))`), so marking it Required made
        // --Validate reject packages that deploy perfectly well.
        [SchemaProperty(Description = "Recommended. SQL run on the server before any deployment work, to confirm this is the right server; a result that is not true stops the run. Skipped when unset.")]
        [JsonProperty(Order = 2)]
        public string ValidationScript { get; set; }

        [JsonProperty(Order = 3)]
        public List<string> TemplateOrder { get; set; } = [];

        [JsonProperty(Order = 4)]
        public Dictionary<string, string> ScriptTokens { get; set; } = [];

        [JsonProperty(Order = 5)]
        public List<ProductFolder> ScriptFolders { get; set; } = [];

        // ServerSettings.json beside Product.json; null when the package has none, and then no server setting is read.
        [JsonIgnore]
        public SettingsFile ServerSettings { get; set; }

        [JsonProperty(Order = 6)]
        [DefaultValue("{{repo_path}}/.git/HEAD")]
        public string BranchNameFile { get; set; } = "{{repo_path}}/.git/HEAD";

        [JsonProperty(Order = 7)]
        [DefaultValue("ref: refs/heads/")]
        public string BeforeBranchNameMask { get; set; } = "ref: refs/heads/";

        [JsonProperty(Order = 8)]
        [DefaultValue("")]
        public string AfterBranchNameMask { get; set; } = "";

        [JsonProperty(Order = 9)]
        public bool? DropUnknownIndexes { get; set; }

        [JsonProperty(Order = 10)]
        public string BaselineValidationScript { get; set; }

        /// <summary>The baseline script before token values are put in, for the message that quotes it.</summary>
        [JsonIgnore]
        public string BaselineValidationScriptAsWritten { get; set; }

        [JsonProperty(Order = 11)]
        public string VersionStampScript { get; set; }

        [JsonConverter(typeof(PlatformJsonConverter))]
        [JsonProperty(Order = 12)]
        public Platform Platform { get; set; }

        [JsonProperty(Order = 13)]
        public string MinimumVersion { get; set; }

        [SchemaProperty]
        [JsonProperty(Order = 14)]
        [JsonConverter(typeof(StringEnumConverter))]
        public CheckConstraintStyle CheckConstraintStyle { get; set; }

        [JsonProperty(Order = 15)]
        [DefaultValue(true)]
        public bool DropTablesRemovedFromProduct { get; set; } = true;

        [JsonProperty(Order = 16)]
        public bool? DropColumnsRemovedFromProduct { get; set; }

        [JsonProperty(Order = 17)]
        public bool? DropForeignKeysRemovedFromProduct { get; set; }

        [JsonProperty(Order = 18)]
        public bool? DropCheckConstraintsRemovedFromProduct { get; set; }

        [JsonProperty(Order = 19)]
        [SchemaProperty(Platforms = [Platform.PostgreSQL])]
        public bool? DropExcludeConstraintsRemovedFromProduct { get; set; }

        [JsonProperty(Order = 20)]
        [SchemaProperty(Platforms = [Platform.SqlServer, Platform.PostgreSQL])]
        public bool? DropStatisticsRemovedFromProduct { get; set; }

        [JsonProperty(Order = 21)]
        public bool? DropIndexesRemovedFromProduct { get; set; }

        [SchemaProperty(Platforms = [Platform.SqlServer])]
        public bool? DropSchemaBoundDependents { get; set; }

        /// <summary>
        /// Product tier of the rebuild-policy cascade. Null inherits from the environment. Unlike the
        /// <c>Drop*RemovedFromProduct</c> flags above it, the levels do not combine — the nearest
        /// declared policy wins whole (<c>PolicyCascade.ResolveCascadedPolicy</c>).
        /// </summary>
        [JsonProperty(Order = 22)]
        public RebuildPolicy RebuildPolicy { get; set; }

        [JsonProperty(Order = 23)]
        [SchemaProperty(Description = "Optional. false keeps the run-once record of a migration script the package does not carry, " +
                                      "even when the PruneObsoleteMigrationTracking setting is on. SchemaShears writes it into every patch.")]
        public bool? PruneObsoleteMigrationTracking { get; set; }

        [JsonProperty(Order = 24)]
        [SchemaProperty(Platforms = [Platform.SqlServer, Platform.PostgreSQL])]
        public bool? DropViewsRemovedFromProduct { get; set; }

        [JsonIgnore]
        public List<ProductFolder> BeforeFolders => ScriptFolders?.FindAll(f => f.QuenchSlot == ProductQuenchSlot.Before) ?? [];

        [JsonIgnore]
        public List<ProductFolder> AfterFolders => ScriptFolders?.FindAll(f => f.QuenchSlot == ProductQuenchSlot.After) ?? [];

        [JsonIgnore]
        public string FilePath { get; set; } = "";

        [JsonIgnore]
        public Dictionary<string, string> QueryTokens { get; set; } = [];

        [JsonIgnore]
        public Dictionary<string, string> NonQueryTokens { get; set; } = [];

        /// <summary>
        /// File-token resolution failures collected instead of thrown when <see cref="Load"/> is
        /// called with <c>tolerateFileTokenErrors: true</c> (--Validate's lenient load). Empty on
        /// the deploy path, which never tolerates an unresolvable file token. Mirrors
        /// <see cref="Template.FileTokenErrors"/> — PackageLoader turns each entry into an
        /// SS-TOK-004 finding.
        /// </summary>
        [JsonIgnore]
        public List<FileTokenError> FileTokenErrors { get; } = [];

        /// <summary>What was found under another spelling than the package's own (<see cref="PackageSpelling"/>).</summary>
        [JsonIgnore]
        public List<LoadNotice> SpellingNotices { get; private set; } = [];

        /// <summary>The files its file tokens name, relative to the package.</summary>
        internal IReadOnlyList<string> TokenFiles { get; private set; } = [];

        /// <summary>The script token overrides whose name matches no token in Product.json; none of them is used.</summary>
        [JsonIgnore]
        public List<string> UnusedTokenOverrides { get; } = [];

        /// <summary>
        /// Loads a Product from a Product.json file path for display purposes only.
        /// Does NOT resolve tokens or load scripts. Use Load() (config-based) for runtime use.
        /// </summary>
        public static Product LoadForDisplay(string productFilePath)
        {
            var product = JsonHelper.ProductLoad(productFilePath);
            product.FilePath = Path.GetDirectoryName(productFilePath) ?? "";
            return product;
        }

        /// <summary>
        /// Loads a Product from the configured SchemaPackagePath (config or zip).
        /// Unified: no platform validation — accepts all platforms.
        /// </summary>
        /// <param name="missingMemberHandling">
        /// Deploy path leaves this at the default (Error) so an unrecognised property still stops
        /// the run. `--Validate` (PackageLoader) passes Ignore instead — it needs Product.Platform
        /// to run its checks at all, and a single misnamed property in Product.json shouldn't take
        /// down every other finding the run would otherwise report; JsonSchemaCheck independently
        /// re-validates the raw Product.json against products.*.schema and reports SS-JSON-001 for
        /// the property regardless of which way this loaded.
        /// </param>
        /// <param name="tolerateFileTokenErrors">
        /// Deploy path leaves this false: an unresolvable <c>ScriptTokens</c> file reference
        /// throws immediately and aborts the run, same as always. `--Validate` (PackageLoader)
        /// passes true so the failure lands in <see cref="FileTokenErrors"/> as a reportable
        /// finding instead of aborting the whole load.
        /// </param>
        public static Product Load(MissingMemberHandling missingMemberHandling = MissingMemberHandling.Error, bool tolerateFileTokenErrors = false)
        {
            var config = FactoryContainer.ResolveOrCreate<IConfigurationRoot>();
            var schemaPackagePath = config[SettingsKeys.SchemaPackagePath] ?? "";

            if (ZipFileWrapper.IsValidZipFile(schemaPackagePath))
            {
                var zipFileWrapper = ZipFileWrapper.GetFromFactory(schemaPackagePath) as ZipFileWrapper;
                _ = ZipDirectoryWrapper.GetFromFactory(zipFileWrapper.ZipEntries);
                schemaPackagePath = ""; // use root of zip
            }
            else if (!DirectoryWrapper.GetFromFactory().Exists(schemaPackagePath))
                throw new RunFailedException($"SchemaPackagePath not found '{schemaPackagePath}'");

            var productFilePath = Path.Combine(schemaPackagePath, "Product.json");
            var product = JsonHelper.ProductLoad(productFilePath, missingMemberHandling);
            product.FilePath = productFilePath;
            OverrideProductScriptTokens(config, product);
            var tokenFiles = TokenHelper.FilesNamedBy(product.ScriptTokens.Values).ToList();
            product.TokenFiles = tokenFiles;
            var tokenErrors = TokenHelper.ResolveFileTokens(product.ScriptTokens, schemaPackagePath, product.Platform, tolerateFileTokenErrors);
            foreach (var tokenError in tokenErrors)
                product.FileTokenErrors.Add(new FileTokenError(product.FilePath, tokenError));
            TokenHelper.RefuseCaseCollidingTokens(product.ScriptTokens.Keys, $"Product.json ({productFilePath})");
            var reserved = product.ScriptTokens.Keys.FirstOrDefault(k => k.Equals("ProductName", StringComparison.OrdinalIgnoreCase));
            if (reserved != null)
                throw new PackageException($"Product.json ({productFilePath}) declares a script token '{reserved}'. " +
                    "ProductName is reserved: it always holds the product's Name. Rename the token.");
            product.ScriptTokens.Add("ProductName", product.Name);

            product.InstanceLoad();
            product.ServerSettings = SettingsFile.LoadIfPresent(Path.Join(schemaPackagePath, SettingsFile.ServerFileName), product.Platform,
                SettingScope.Server, missingMemberHandling, tolerateDeclarationErrors: tolerateFileTokenErrors);
            product.ServerSettings?.ResolveTokens(product.ScriptTokens.ToList(), product.Platform);
            product.SpellingNotices = new PackageSpelling(schemaPackagePath).Notices(product.ScriptFolders.Select(f => f.FolderPath),
                ["Product.json", SettingsFile.ServerFileName, .. tokenFiles]);

            return product;
        }

        /// <summary>
        /// Saves a Product to a JSON file using canonical platform serialization.
        /// </summary>
        public static void Save(string filePath, Product product)
        {
            JsonHelper.Write(filePath, product);
        }

        private static void OverrideProductScriptTokens(IConfigurationRoot config, Product product)
        {
            var overrides = GetScriptTokensFromAppConfig(config).ToDictionary(o => o.Key, o => o.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var name in product.ScriptTokens.Keys.Where(k => overrides.TryGetValue(k, out var value) && value != "").ToList())
                product.ScriptTokens[name] = overrides[name];
            product.UnusedTokenOverrides.AddRange(overrides.Keys.Except(product.ScriptTokens.Keys, StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase));
        }

        private static IEnumerable<KeyValuePair<string, string>> GetScriptTokensFromAppConfig(IConfigurationRoot config)
        {
            return config.GetSection(SettingsKeys.ScriptTokens)
                .AsEnumerable(makePathsRelative: true)
                .Where(x => x.Value != null);
        }

        internal void InstanceLoad()
        {
            QueryTokens = TokenHelper.SplitOutQueryTokens(ScriptTokens);
            NonQueryTokens = ScriptTokens;
            var scriptTokens = ScriptTokens.ToList();
            foreach (var folder in ScriptFolders)
                folder.LoadSqlFiles(Path.GetDirectoryName(FilePath) ?? "", scriptTokens, Platform);
            ValidationScript = SqlScript.TokenReplace(ValidationScript ?? "", scriptTokens);
            BaselineValidationScriptAsWritten = BaselineValidationScript;
            BaselineValidationScript = SqlScript.TokenReplace(BaselineValidationScript ?? "", scriptTokens);
            VersionStampScript = SqlScript.TokenReplace(VersionStampScript ?? "", scriptTokens);
        }
    }
}
