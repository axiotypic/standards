# PSScriptAnalyzer's rules for every script. The PowerShell extension for Visual Studio Code reads this file too.
# Every default rule is on, apart from the two excluded. The rules set below are off by default. They hold scripts
# to .editorconfig and one brace style. PSUseConsistentIndentation stays off, because it rejects aligned continuation
# lines. Suppress a finding where it occurs, with SuppressMessageAttribute and the reason.
@{
    ExcludeRules = @(
        # Scripts tell whoever runs them what they do. Write-Host is for that, and CI shows it.
        'PSAvoidUsingWriteHost'
        # Files are UTF-8 without a byte order mark, as .editorconfig sets. This rule asks for one.
        'PSUseBOMForUnicodeEncodedFile'
    )
    Rules = @{
        PSAvoidLongLines = @{
            Enable = $true
            MaximumLineLength = 120
        }
        PSAvoidSemicolonsAsLineTerminators = @{
            Enable = $true
        }
        PSPlaceCloseBrace = @{
            Enable = $true
            IgnoreOneLineBlock = $true
            NewLineAfter = $false
            NoEmptyLineBefore = $true
        }
        PSPlaceOpenBrace = @{
            Enable = $true
            IgnoreOneLineBlock = $true
            NewLineAfter = $true
            OnSameLine = $true
        }
        PSUseConsistentWhitespace = @{
            Enable = $true
        }
        PSUseCorrectCasing = @{
            Enable = $true
        }
    }
}
