#Requires -Version 7.4
# Local Docker only. The caller has already restricted access to .runtime.
param([Parameter(Mandatory)][string]$Password)
$ErrorActionPreference = 'Stop'
$directory = Join-Path $PSScriptRoot '../.runtime/certs/admin/tokens'
New-Item -ItemType Directory -Force -Path $directory | Out-Null
foreach ($purpose in 'Signing','Encryption') {
    $path = Join-Path $directory "$purpose.pfx"
    if (Test-Path -LiteralPath $path) {
        $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($path, $Password,
            [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
        try {
            if (-not $cert.HasPrivateKey -or $cert.NotAfter.ToUniversalTime() -lt [DateTime]::UtcNow.AddDays(7)) {
                throw "Renew the local $purpose certificate explicitly before starting 4OpenOrchestrator."
            }
        } finally { $cert.Dispose() }
        continue
    }
    $key = [Security.Cryptography.RSA]::Create(3072)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new("CN=4Open local $purpose", $key,
            [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $usage = if ($purpose -eq 'Signing') { 'DigitalSignature' } else { 'KeyEncipherment' }
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(
            [Security.Cryptography.X509Certificates.X509KeyUsageFlags]$usage, $true))
        $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddDays(365))
        try {
            $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew)
            try { $stream.Write($cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $Password)) }
            finally { $stream.Dispose() }
        } finally { $cert.Dispose() }
    } finally { $key.Dispose() }
}
