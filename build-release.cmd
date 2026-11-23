@echo off
setlocal
pushd "%~dp0" || exit /b 1
dotnet publish "ProcessYard.App\ProcessYard.App.csproj" --configuration Release --output "out\Release" -p:DebugType=None -m:1 -nr:false
set "publish_exit=%errorlevel%"
popd
exit /b %publish_exit%
