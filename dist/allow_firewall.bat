@echo off
echo Adding Windows Firewall rules for LanSync (TCP 45778,39778,29778,19778,55778 and UDP 45777)...
netsh advfirewall firewall delete rule name="LanSync TCP 45778" >nul 2>&1
netsh advfirewall firewall delete rule name="LanSync UDP 45777" >nul 2>&1
netsh advfirewall firewall add rule name="LanSync TCP 45778" dir=in action=allow protocol=TCP localport=45778,39778,29778,19778,55778 profile=any
netsh advfirewall firewall add rule name="LanSync UDP 45777" dir=in action=allow protocol=UDP localport=45777 profile=any
if %errorlevel% neq 0 (
    echo.
    echo [ERROR] Please right-click this file and select "Run as administrator"!
) else (
    echo.
    echo [OK] Firewall rules added successfully! You can now use LanSync over LAN / Tailscale.
)
pause
