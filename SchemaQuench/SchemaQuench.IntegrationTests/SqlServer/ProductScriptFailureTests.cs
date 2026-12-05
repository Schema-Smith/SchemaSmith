// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[TestFixture]
public class ProductScriptFailureTests : ProductScriptFailureSharedTests
{
    private readonly IConfigurationRoot _config = FactoryContainer.Resolve<IConfigurationRoot>();

    protected override Platform Platform => Platform.SqlServer;
    protected override string ProductPlatformFolder => "SqlServer";
    protected override IConfigurationRoot Config => _config;
    protected override string AdminConnectionString => ConnectionString.Build(Platform.SqlServer, _config["Target:Server"], "master",
        _config["Target:User"], _config["Target:Password"], _config["Target:Port"], ConnectionString.ReadProperties(_config, "Target:ConnectionProperties"));
    protected override string MainDb => _config["ScriptTokens:MainDB"];
}
