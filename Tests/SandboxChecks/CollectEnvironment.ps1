param([string] $OutputPath = 'C:\NPP-Audit\environment-before.json')
$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'This probe must run inside Windows Sandbox.' }
$proxyKey = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
$snapshot = [ordered]@{
    User = $env:USERNAME
    ProxyEnable = $proxyKey.ProxyEnable
    ProxyServer = $proxyKey.ProxyServer
    AutoConfigURL = $proxyKey.AutoConfigURL
    WinHttp = (netsh.exe winhttp show proxy | Out-String)
    Routes = (route.exe print -4 | Out-String)
    Dns = @(Get-DnsClientServerAddress | Select-Object InterfaceAlias, AddressFamily, ServerAddresses)
    Processes = @(Get-Process NPP, v2rayN, xray, sing-box -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, Path)
    Driver = @(Get-Service -Name netfilter2,NppRoutingFilter,NppRoutingDriverHost,NppRoutingDriverHostDev -ErrorAction SilentlyContinue | Select-Object Name, Status)
}
$snapshot | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $OutputPath -Encoding UTF8
