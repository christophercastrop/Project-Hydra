$m = Join-Path ([IO.Path]::GetTempPath()) 'ren01-medicion.txt'; if (Test-Path $m) { Remove-Item $m }
$c = @('-c', 'Release', '--nologo', '-nr:false', '-maxcpucount:4', '-v', 'minimal', '-p:TreatWarningsAsErrors=true')
dotnet test tests/CaeManager.Application.Tests @c --filter 'FullyQualifiedName~Inbound'
$pruebas = $LASTEXITCODE
if (Test-Path $m) { Write-Output 'MEDICION'; Get-Content $m } else { Write-Output 'SIN-MEDICION' }
dotnet test tests/CaeManager.Web.Tests @c --filter 'FullyQualifiedName~Bitacora|FullyQualifiedName~InicioGen2|FullyQualifiedName~Inbound'
$web = $LASTEXITCODE
dotnet test tests/CaeManager.Architecture.Tests @c
$arquitectura = $LASTEXITCODE
dotnet build -c Release --nologo -v q -nr:false -maxcpucount:4
$solucion = $LASTEXITCODE
Write-Output "PRUEBAS=$pruebas WEB=$web ARQUITECTURA=$arquitectura SOLUCION=$solucion"
exit ([Math]::Max([Math]::Max($pruebas, $web), [Math]::Max($arquitectura, $solucion)))