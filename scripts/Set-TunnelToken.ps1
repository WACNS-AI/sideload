<#
.SYNOPSIS
  Stores the Cloudflare tunnel token as the TUNNEL_TOKEN secret of the IPAHub GitHub repository.

.DESCRIPTION
  Paste the WHOLE install command Cloudflare shows for the tunnel (any of the Docker, Windows, macOS or Linux
  variants). The script finds the token in it, checks that it is a real tunnel token, and stores it with
  `gh secret set`. Nothing is echoed: the paste is read as hidden input and the token is never printed.

  If the repository does not exist yet, the token is saved encrypted for your Windows account only (DPAPI) in
  %USERPROFILE%\.ipahub\tunnel-token.dpapi. Run again with -FromSaved once the repository exists; the saved copy
  is deleted after it has been stored in GitHub.

.EXAMPLE
  pwsh scripts/Set-TunnelToken.ps1
.EXAMPLE
  pwsh scripts/Set-TunnelToken.ps1 -FromSaved
#>
[CmdletBinding()]
param(
    [string]$Repo = 'WACNS-AI/sideload',
    [switch]$FromSaved
)

$ErrorActionPreference = 'Stop'
$savedPath = Join-Path $env:USERPROFILE '.ipahub\tunnel-token.dpapi'
Add-Type -AssemblyName System.Security

function Get-TokenFromText([string]$text) {
    # Cloudflare commands end with the token: "... --token eyJ..." (Docker/Linux) or "... service install eyJ..." (Windows).
    $m = [regex]::Match($text, '--token[=\s]+["'']?([A-Za-z0-9_\-+/=]{40,})')
    if (-not $m.Success) { $m = [regex]::Match($text, '\b(eyJ[A-Za-z0-9_\-+/=]{40,})') }
    if (-not $m.Success) { return $null }
    return $m.Groups[1].Value.Trim('"', "'")
}

function Test-TunnelToken([string]$token) {
    # A tunnel token is base64 JSON: {"a": account tag, "t": tunnel id, "s": secret}.
    try {
        $b64 = $token.Replace('-', '+').Replace('_', '/')
        switch ($b64.Length % 4) { 2 { $b64 += '==' } 3 { $b64 += '=' } }
        $json = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64)) | ConvertFrom-Json
        return [bool]($json.a -and $json.t -and $json.s)
    } catch { return $false }
}

function Test-RepoExists {
    gh repo view $Repo --json name 2>$null | Out-Null
    return $LASTEXITCODE -eq 0
}

function Set-Secret([string]$token) {
    gh secret set TUNNEL_TOKEN --repo $Repo --body $token | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "gh secret set failed (is gh signed in with access to $Repo?)" }
}

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'GitHub CLI (gh) is not installed or not on PATH.' }

if ($FromSaved) {
    if (-not (Test-Path $savedPath)) { throw "No saved token at $savedPath. Run without -FromSaved and paste the command." }
    $bytes = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($savedPath), $null, 'CurrentUser')
    $token = [Text.Encoding]::UTF8.GetString($bytes)
} else {
    Write-Host 'Paste the whole Cloudflare install command, then press Enter (input is hidden):'
    $secure = Read-Host -AsSecureString
    $text = [Net.NetworkCredential]::new('', $secure).Password
    $token = Get-TokenFromText $text
    if (-not $token) { throw 'Could not find a token in what you pasted. Copy the full command from the Cloudflare tunnel page.' }
}

if (-not (Test-TunnelToken $token)) { throw 'That text does not decode as a Cloudflare tunnel token. Nothing was stored.' }

if (Test-RepoExists) {
    Set-Secret $token
    if (Test-Path $savedPath) { Remove-Item $savedPath -Force }
    Write-Host "Stored TUNNEL_TOKEN in $Repo." -ForegroundColor Green
} else {
    New-Item -ItemType Directory -Force (Split-Path $savedPath) | Out-Null
    $enc = [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($token), $null, 'CurrentUser')
    [IO.File]::WriteAllBytes($savedPath, $enc)
    Write-Host "$Repo does not exist yet. The token is saved encrypted for your Windows account at $savedPath." -ForegroundColor Yellow
    Write-Host 'After the repository is created, run:  pwsh scripts/Set-TunnelToken.ps1 -FromSaved'
}
