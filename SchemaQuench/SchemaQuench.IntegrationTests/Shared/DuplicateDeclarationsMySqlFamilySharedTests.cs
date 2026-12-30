// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>What <see cref="DuplicateDeclarationsSharedTests"/> says of scripts that only MySQL and MariaDB read this way.</summary>
public abstract class DuplicateDeclarationsMySqlFamilySharedTests : DuplicateDeclarationsSharedTests
{
    /// <summary>Whether two triggers whose names differ only in case are two to this server's DROP TRIGGER.</summary>
    protected abstract bool KeepsTriggersThatDifferInCase { get; }

    private string Triggers() => Convert.ToString(Scalar($"SELECT GROUP_CONCAT(TRIGGER_NAME, ' ', EVENT_MANIPULATION ORDER BY EVENT_MANIPULATION) FROM INFORMATION_SCHEMA.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME LIKE '{Prefix}%'"));

    private static string TriggerScript(string name, string when) =>
        $"DROP TRIGGER IF EXISTS `{Prefix}_{name}`;\nCREATE TRIGGER `{Prefix}_{name}` BEFORE {when} ON `{Prefix}_t_trg` FOR EACH ROW SET NEW.a = 1;\n";

    [Test]
    public void TwoTriggerScriptsThatDifferOnlyInCase_AreRefusedWhereTheServerWouldLoseOne_AndDeployElsewhere()
    {
        WritePackage("""{ "FolderPath": "Triggers", "QuenchSlot": "AfterTablesObjects" }""", "Triggers");
        WriteFile("Tables", $"{Prefix}_t_trg.json", TableFile($"{Prefix}_t_trg").Json.ToString());
        WriteFile("Triggers", "a.sql", TriggerScript("Nme", "INSERT"));
        Deploy();
        WriteFile("Triggers", "b.sql", TriggerScript("nme", "UPDATE"));

        if (KeepsTriggersThatDifferInCase)
        {
            Deploy(skipUnchanged: false);
            Deploy(skipUnchanged: false);
            Assert.That(Triggers(), Is.EqualTo($"{Prefix}_Nme INSERT,{Prefix}_nme UPDATE"));
            return;
        }

        foreach (var whatIf in new[] { true, false })
        {
            var refused = Deploy(expectSuccess: false, whatIf: whatIf);
            Assert.That(string.Join("\n", refused.Log), Does.Contain($"'{Prefix}_Nme'").And.Contain($"'{Prefix}_nme'").And.Contain("drops one of the two"), $"whatIf {whatIf}");
            Assert.That(Triggers(), Is.EqualTo($"{Prefix}_Nme INSERT"), "the trigger that was there stays");
        }
    }
}
