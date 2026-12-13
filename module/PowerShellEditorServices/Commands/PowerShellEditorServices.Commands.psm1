# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

try
{
    Microsoft.PowerShell.Utility\Import-LocalizedData -BindingVariable Strings -FileName Strings -ErrorAction Ignore
}
catch
{
    # Importing localized data is best-effort. A failure here (for example, a
    # module autoload conflict on some Windows PowerShell servicing builds)
    # must not abort loading the rest of the module.
}

try
{
    $commandFiles = @(
        Microsoft.PowerShell.Management\Get-ChildItem -Path "$PSScriptRoot\Public\*.ps1" -ErrorAction Stop |
            ForEach-Object { $_.FullName }
    )
}
catch
{
    # Fall back to .NET directory enumeration, which does not require
    # autoloading Microsoft.PowerShell.Management. On servicing builds where
    # autoloading that module conflicts with type data already carried by the
    # session, the Get-ChildItem above throws instead of returning files, and
    # without this fallback no commands would be defined or exported at all.
    $commandFiles = [System.IO.Directory]::GetFiles("$PSScriptRoot/Public", "*.ps1")
    [System.Array]::Sort($commandFiles)
}

foreach ($commandFile in $commandFiles)
{
    . $commandFile
}

Microsoft.PowerShell.Core\Export-ModuleMember -Function *-*
