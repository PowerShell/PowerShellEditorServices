# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

try
{
    Microsoft.PowerShell.Management\Get-Item function:Clear-Host | Microsoft.PowerShell.Management\Set-Item function:__clearhost
}
catch
{
    # Capturing the built-in Clear-Host function is best-effort. A failure
    # here (for example, a module autoload conflict on some Windows
    # PowerShell servicing builds) must not abort loading the remaining
    # command files, this one included.
}

function Clear-Host {
    [Alias('cls')]
    param()

    __clearhost
    if ($host.Runspace.LanguageMode -eq [System.Management.Automation.PSLanguageMode]::FullLanguage) {
        $psEditor.Window.Terminal.Clear()
    }
}

if (!$IsMacOS -or $IsLinux) {
    try
    {
        Microsoft.PowerShell.Utility\Set-Alias -Name clear -Value Clear-Host -Option AllScope
    }
    catch
    {
        # Alias registration is best-effort; see the capture above.
    }
}
