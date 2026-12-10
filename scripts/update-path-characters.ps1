<#
    Copies the characters a path may hold from sisula's core/sisula.js (pathCharacterPattern, generated there by
    tools/update-path-characters.js) into clr/SisulaRenderer.cs, between the lines "// <path-characters>" and
    "// </path-characters>", so that both renderers take the same names. Run it after sisula has regenerated its pattern
    for a newer Unicode version.

    Usage: .\scripts\update-path-characters.ps1 [-Sisula <sisula checkout>]

    The JavaScript is a sum of string literals that hold the characters as \uXXXX escapes, which C# reads the same way, so
    the literals are copied as they are.
#>
[CmdletBinding()]
param(
    [string] $Sisula
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Sisula) { $Sisula = Join-Path (Split-Path -Parent $root) 'sisula' }
$js = [IO.File]::ReadAllText((Join-Path $Sisula 'core\sisula.js'))
$m = [regex]::Match($js, 'function pathCharacterPattern\(\)\s*\{(?<body>[\s\S]*?)\n\}')
if (-not $m.Success) { throw 'pathCharacterPattern() was not found in core/sisula.js.' }
$body = $m.Groups['body'].Value
$version = [regex]::Match($body, 'Unicode [0-9.]+').Value
$return = [regex]::Match($body, 'return\s+(?<expr>[\s\S]*?);').Groups['expr'].Value
$literals = @([regex]::Matches($return, '"(?:[^"\\]|\\.)*"') | ForEach-Object { $_.Value })
if ($literals.Count -eq 0) { throw 'pathCharacterPattern() holds no string literals.' }
foreach ($l in $literals) {
    if ([regex]::IsMatch($l, '\\(?!u[0-9a-fA-F]{4})')) { throw "An escape other than \uXXXX, which C# might read otherwise: $l" }
}

$file = Join-Path $root 'clr\SisulaRenderer.cs'
$text = [IO.File]::ReadAllText($file)
$newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
$lines = @("    // <path-characters> $version, copied from sisula's core/sisula.js by scripts/update-path-characters.ps1",
    '    private const string PathCharacters =')
for ($i = 0; $i -lt $literals.Count; $i++) {
    $lines += '        ' + $literals[$i] + $(if ($i -lt $literals.Count - 1) { ' +' } else { ';' })
}
$lines += '    // </path-characters>'
$region = [regex]::new('    // <path-characters>[^\n]*\n[\s\S]*?    // </path-characters>')
if (-not $region.IsMatch($text)) { throw 'The lines "// <path-characters>" and "// </path-characters>" were not found in clr/SisulaRenderer.cs.' }
$text = $region.Replace($text, ($lines -join $newline), 1)
[IO.File]::WriteAllText($file, $text, (New-Object Text.UTF8Encoding($false)))
"clr\SisulaRenderer.cs: the path characters of $version ($($literals.Count) lines) from $Sisula"
