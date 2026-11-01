param([switch]$PrintHash)

$ErrorActionPreference = 'Stop'
$securePassword = Read-Host 'Mật khẩu quản trị (ít nhất 8 ký tự)' -AsSecureString
$plainPassword = [System.Net.NetworkCredential]::new('', $securePassword).Password
if ($plainPassword.Length -lt 8 -or $plainPassword.Length -gt 256) {
    throw 'Mật khẩu phải dài từ 8 đến 256 ký tự.'
}
$salt = New-Object byte[] 16
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($salt) }
finally { $rng.Dispose() }
$kdf = [Security.Cryptography.Rfc2898DeriveBytes]::new(
    $plainPassword, $salt, 210000, [Security.Cryptography.HashAlgorithmName]::SHA256)
try { $hash = $kdf.GetBytes(32) }
finally { $kdf.Dispose() }
$setting = [Convert]::ToBase64String($salt) + ':' + [Convert]::ToBase64String($hash)
dotnet user-secrets set 'Admin:PasswordHash' $setting
if ($LASTEXITCODE -ne 0) { throw 'Không lưu được mật khẩu quản trị.' }
if ($PrintHash) { Write-Output $setting }
$plainPassword = $null
