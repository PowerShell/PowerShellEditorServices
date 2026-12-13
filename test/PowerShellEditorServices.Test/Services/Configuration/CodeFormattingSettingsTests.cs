// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.PowerShell.EditorServices.Services.Configuration;
using Newtonsoft.Json;
using Xunit;

namespace PowerShellEditorServices.Test.Services.Configuration
{
    public class CodeFormattingSettingsTests
    {
        [Fact]
        public void SpaceWithinParenthesesDefaultsToFalse()
        {
            CodeFormattingSettings settings = new();

            Hashtable ruleSettings = GetUseConsistentWhitespaceSettings(settings);

            Assert.Equal(false, ruleSettings["CheckSpaceWithinParentheses"]);
        }

        [Fact]
        public void MapsSpaceWithinParenthesesToPssaSetting()
        {
            CodeFormattingSettings settings = new() { SpaceWithinParentheses = true };

            Hashtable ruleSettings = GetUseConsistentWhitespaceSettings(settings);

            Assert.Equal(true, ruleSettings["CheckSpaceWithinParentheses"]);
        }

        [Fact]
        public void DeserializesSpaceWithinParenthesesFromClientSettings()
        {
            CodeFormattingSettings settings = JsonConvert.DeserializeObject<CodeFormattingSettings>(
                "{ \"SpaceWithinParentheses\": true }");

            Assert.True(settings.SpaceWithinParentheses);
        }

        private static Hashtable GetUseConsistentWhitespaceSettings(CodeFormattingSettings settings)
        {
            Hashtable pssaSettings = settings.GetPSSASettingsHashtable(
                tabSize: 4,
                insertSpaces: true,
                NullLogger.Instance);
            return (Hashtable)((Hashtable)pssaSettings["Rules"])["PSUseConsistentWhitespace"];
        }
    }
}
