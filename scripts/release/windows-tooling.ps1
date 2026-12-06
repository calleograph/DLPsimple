$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$installer = Join-Path $env:RUNNER_TEMP 'innosetup-6.7.4.exe'
$compilerRoot = Join-Path $env:RUNNER_TEMP 'dlpsimple-inno-6.7.4'
$expected = 'A549929319F9120716677C685535CA4671E4B937B5FDC87E2585F32D8EB30E8C'
Invoke-WebRequest -Uri 'https://github.com/jrsoftware/issrc/releases/download/is-6_7_4/innosetup-6.7.4.exe' -OutFile $installer
if ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ne $expected) {
    throw 'Контрольная сумма Inno Setup не совпадает.'
}
$arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/SP-', '/NORESTART', "/DIR=`"$compilerRoot`"")
$result = Start-Process -FilePath $installer -ArgumentList $arguments -Wait -PassThru
if ($result.ExitCode -ne 0) {
    throw "Сбой установки Inno Setup. Код $($result.ExitCode)."
}
$compiler = Join-Path $compilerRoot 'ISCC.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'Компилятор Inno Setup отсутствует после установки.'
}
"DLP_ISCC=$compiler" | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
