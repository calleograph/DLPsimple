param(
    [Parameter(Mandatory)][string]$Executable,
    [string]$ExpectedSigner = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$path = (Resolve-Path -LiteralPath $Executable).Path
if ($ExpectedSigner) {
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $ExpectedSigner) {
        throw 'Утилита удалённой установки подписана непредусмотренным сертификатом или подпись недействительна.'
    }
}
$version = (Get-Item -LiteralPath $path).VersionInfo.ProductVersion
$expected = (Get-Content VERSION -Raw).Trim()
$pattern = '^' + [regex]::Escape($expected) + '(\+[0-9a-fA-F]+|\.0+)?$'
if ($version -and $version -notmatch $pattern) {
    throw "Версия утилиты $version не совпадает с VERSION $expected."
}
$process = Start-Process -FilePath $path -ArgumentList '--self-test' -Wait -PassThru
if ($process.ExitCode -ne 0) { throw "Самопроверка утилиты удалённой установки завершилась кодом $($process.ExitCode)." }
Write-Output 'Утилита удалённой установки: запуск и самопроверка пройдены.'
