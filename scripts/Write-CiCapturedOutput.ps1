#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(ValueFromPipeline)]
    [AllowNull()]
    [object] $InputObject
)

process {
    # Keep evidence visible even when the caller never finishes collecting its output.
    Write-Host $InputObject
    $InputObject
}
