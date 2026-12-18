param(
    [Parameter(Mandatory = $true)][string] $Exe,
    [Parameter(Mandatory = $true)][string] $Cer
)
$ErrorActionPreference = 'Stop'

$public = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($Cer)
$cert = Get-Item "Cert:\CurrentUser\My\$($public.Thumbprint)" -ErrorAction SilentlyContinue
if (-not $cert -or -not $cert.HasPrivateKey) {
    Write-Output "warning LELVESIGN: no private key for $($public.Subject) ($($public.Thumbprint)) in Cert:\CurrentUser\My, so Lelve.exe stays unsigned and games will refuse its connection."
    exit 0
}

$existing = Get-AuthenticodeSignature -FilePath $Exe
if ($existing.SignerCertificate -and $existing.SignerCertificate.Thumbprint -eq $cert.Thumbprint) { exit 0 }

$result = Set-AuthenticodeSignature -FilePath $Exe -Certificate $cert -HashAlgorithm SHA256
if ($result.Status -ne 'Valid') {
    Write-Output "error LELVESIGN: signing $Exe failed: $($result.Status) $($result.StatusMessage)"
    exit 1
}
Write-Output "signed $Exe ($($cert.Subject), $($cert.Thumbprint))"
