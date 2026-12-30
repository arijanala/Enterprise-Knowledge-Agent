[CmdletBinding()]
param(
    [string]$OpenCodeModel,
    [string]$OpenCodeExecutable,
    [switch]$Local,
    [switch]$K8sDemo,
    [string]$KubernetesBaseUrl,
    [switch]$Stop,
    [switch]$StopInfrastructure,
    [switch]$RemoveVolumes,
    [switch]$SkipInfrastructure,
    [switch]$SkipBuild,
    [switch]$SkipMigration,
    [ValidateRange(30, 1800)]
    [int]$ReadyTimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$ProjectRoot = $PSScriptRoot
$RunDirectory = Join-Path $ProjectRoot 'data/run'
$ProcessFile = Join-Path $RunDirectory 'processes.json'
$ComposeFile = Join-Path $ProjectRoot 'infrastructure/docker-compose.yml'
$DocumentRoot = Join-Path $ProjectRoot 'data/documents'

function Assert-NativeSuccess([string]$Operation) {
    if ($LASTEXITCODE -ne 0) { throw "$Operation failed with exit code $LASTEXITCODE." }
}

# Native tools write progress to stderr. Windows PowerShell turns that into an ErrorRecord,
# which $ErrorActionPreference='Stop' would treat as fatal even when the tool succeeded.
function Invoke-Compose([string]$Operation, [string[]]$Arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & docker compose -f $ComposeFile @Arguments 2>&1 | ForEach-Object { Write-Host $_ }
    }
    finally {
        $ErrorActionPreference = $previous
    }
    Assert-NativeSuccess $Operation
}

function Test-Compose([string[]]$Arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & docker compose -f $ComposeFile @Arguments *> $null
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return $LASTEXITCODE -eq 0
}

function Test-DockerEngine {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { return $false }
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & docker info *> $null } finally { $ErrorActionPreference = $previous }
    return $LASTEXITCODE -eq 0
}

function Test-ComposeStackRunning {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $services = & docker compose -f $ComposeFile --profile app ps --services 2>$null
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return $LASTEXITCODE -eq 0 -and ($services -contains 'api')
}

function Get-EnvFileSetting([string]$Name, [string]$Default) {
    $value = [Environment]::GetEnvironmentVariable($Name)
    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }

    $envFile = Join-Path $ProjectRoot 'infrastructure/.env'
    if (Test-Path -LiteralPath $envFile) {
        foreach ($line in Get-Content -LiteralPath $envFile) {
            $trimmed = $line.Trim()
            if ($trimmed.Length -eq 0 -or $trimmed.StartsWith('#')) { continue }
            $parts = $trimmed.Split('=', 2)
            if ($parts.Count -eq 2 -and $parts[0].Trim() -eq $Name) {
                $candidate = $parts[1].Trim().Trim('"').Trim("'")
                if ($candidate.Length -gt 0) { return $candidate }
            }
        }
    }
    return $Default
}

function Read-JsonConfig([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    return Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json
}

function Get-ConfiguredOpenCodeModel {
    $settings = Read-JsonConfig (Join-Path $ProjectRoot 'src/KnowledgeAgent.Api/appsettings.json')
    $development = Read-JsonConfig (Join-Path $ProjectRoot 'src/KnowledgeAgent.Api/appsettings.Development.json')
    if ($development -and $development.PSObject.Properties['OpenCode'] -and -not [string]::IsNullOrWhiteSpace($development.OpenCode.Model)) {
        return $development.OpenCode.Model
    }
    if ($settings -and $settings.PSObject.Properties['OpenCode'] -and -not [string]::IsNullOrWhiteSpace($settings.OpenCode.Model)) {
        return $settings.OpenCode.Model
    }
    return $null
}

function Get-OpenCodeSettings {
    $settings = Read-JsonConfig (Join-Path $ProjectRoot 'src/KnowledgeAgent.Api/appsettings.json')
    $development = Read-JsonConfig (Join-Path $ProjectRoot 'src/KnowledgeAgent.Api/appsettings.Development.json')
    $settingsOpenCode = if ($settings -and $settings.PSObject.Properties['OpenCode']) { $settings.OpenCode } else { $null }
    $developmentOpenCode = if ($development -and $development.PSObject.Properties['OpenCode']) { $development.OpenCode } else { $null }
    $model = $OpenCodeModel
    if ([string]::IsNullOrWhiteSpace($model)) { $model = $env:OpenCode__Model }
    if ([string]::IsNullOrWhiteSpace($model)) { $model = Get-ConfiguredOpenCodeModel }
    if ([string]::IsNullOrWhiteSpace($model)) {
        throw 'Set OpenCode:Model in appsettings or pass -OpenCodeModel. Choose a local/free model/provider to avoid API charges.'
    }

    $executable = $OpenCodeExecutable
    if ([string]::IsNullOrWhiteSpace($executable)) { $executable = $env:OPENCODE_CLI_PATH }
    if ([string]::IsNullOrWhiteSpace($executable) -and $developmentOpenCode -and $developmentOpenCode.PSObject.Properties['Executable']) { $executable = $developmentOpenCode.Executable }
    if ([string]::IsNullOrWhiteSpace($executable) -and $settingsOpenCode -and $settingsOpenCode.PSObject.Properties['Executable']) { $executable = $settingsOpenCode.Executable }

    $isDefault = [string]::IsNullOrWhiteSpace($executable) -or $executable -in @('opencode', 'opencode.exe')
    if ($isDefault -and $env:OPENCODE_CLI_PATH) { $executable = $env:OPENCODE_CLI_PATH; $isDefault = $false }
    if ($isDefault -and $env:APPDATA) {
        $npmRoot = Join-Path $env:APPDATA 'npm/node_modules'
        $candidates = @(
            (Join-Path $npmRoot '@opencode/cli/bin/opencode.exe'),
            (Join-Path $npmRoot 'opencode-ai/bin/opencode.exe'),
            (Join-Path $env:APPDATA 'npm/opencode.exe')
        )
        $executable = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
    if ([string]::IsNullOrWhiteSpace($executable)) {
        $command = Get-Command opencode.exe -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($command) { $executable = $command.Source }
        elseif ($env:OS -ne 'Windows_NT') { $executable = 'opencode' }
    }
    if ([string]::IsNullOrWhiteSpace($executable)) {
        throw 'OpenCode CLI was not found. Install it or set OPENCODE_CLI_PATH / -OpenCodeExecutable.'
    }

    return @{ Model = $model; Executable = $executable }
}

function Read-K8sDemoSettings {
    $envFile = Join-Path $ProjectRoot 'infrastructure/.env.k8s-demo'
    if (-not (Test-Path -LiteralPath $envFile)) {
        throw 'Missing infrastructure/.env.k8s-demo. Run ./scripts/k8s-demo.ps1 up first.'
    }
    $values = @{}
    foreach ($line in Get-Content -LiteralPath $envFile) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -eq 0 -or $trimmed.StartsWith('#')) { continue }
        $parts = $trimmed.Split('=', 2)
        if ($parts.Count -eq 2) { $values[$parts[0].Trim()] = $parts[1].Trim() }
    }
    foreach ($required in @('K8S_DEMO_API_URL', 'K8S_DEMO_NAMESPACE', 'K8S_DEMO_TOKEN', 'K8S_DEMO_CA_DATA')) {
        if (-not $values.ContainsKey($required) -or [string]::IsNullOrWhiteSpace($values[$required])) {
            throw "infrastructure/.env.k8s-demo is missing $required. Run ./scripts/k8s-demo.ps1 up again."
        }
    }
    $apiUrl = $values['K8S_DEMO_API_URL'] -replace 'host\.docker\.internal', '127.0.0.1'
    return @{
        'Integrations__Kubernetes__Enabled' = 'true'
        'Integrations__Kubernetes__BaseUrl' = "$($apiUrl.TrimEnd('/'))/"
        'Integrations__Kubernetes__Namespace' = $values['K8S_DEMO_NAMESPACE']
        'Integrations__Kubernetes__Token' = $values['K8S_DEMO_TOKEN']
        'Integrations__Kubernetes__CertificateAuthorityData' = $values['K8S_DEMO_CA_DATA']
        'Integrations__Kubernetes__TimeoutSeconds' = '5'
        'Integrations__Kubernetes__MaxReplicas' = '4'
        'Integrations__Kubernetes__MaxDeployments' = '20'
        'Integrations__Health__Enabled' = 'true'
        'Integrations__Health__BaseUrl' = 'http://127.0.0.1:18080/'
        'Integrations__Health__StatusPath' = '/status'
        'Integrations__Health__ReadyPath' = '/readyz'
        'Integrations__Health__StaleAfterSeconds' = '30'
        'Integrations__Health__TimeoutSeconds' = '5'
        'Agent__ApprovalEnvironment' = 'development'
        'Agent__ApprovalRules__0__Tool' = 'scale_deployment'
        'Agent__ApprovalRules__0__Environment' = 'development'
        'Agent__ApprovalRules__0__Action' = 'require_approval'
        'Agent__ApprovalRules__0__MaxReplicas' = '4'
        'Agent__ApprovalRules__0__AllowedDeployments__0' = 'payments-api'
    }
}

function Stop-ManagedProcesses {
    if (-not (Test-Path -LiteralPath $ProcessFile)) { return }
    $entries = Get-Content -Raw -LiteralPath $ProcessFile | ConvertFrom-Json
    foreach ($entry in @($entries)) {
        $targetDll = [IO.Path]::GetFullPath([string]$entry.DllPath)
        $processId = [int]$entry.ProcessId
        $processInfo = Get-CimInstance Win32_Process -Filter "ProcessId = $processId" -ErrorAction SilentlyContinue
        if ($processInfo -and $processInfo.CommandLine -and $processInfo.CommandLine.IndexOf($targetDll, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
            Write-Host "Stopped $($entry.Name) (PID $processId)."
        }
    }
    Remove-Item -LiteralPath $ProcessFile -Force -ErrorAction SilentlyContinue
}

function Wait-Http([string]$Url, [string]$Name, [int]$TimeoutSeconds, [int]$ProcessId = 0, [string]$ErrorLog = '') {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($ProcessId -gt 0 -and -not (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) {
            if ($ErrorLog -and (Test-Path -LiteralPath $ErrorLog)) { Get-Content -Tail 30 -LiteralPath $ErrorLog }
            throw "$Name process exited before becoming ready."
        }
        try {
            $null = Invoke-RestMethod -Uri $Url -Method Get -TimeoutSec 4
            return
        }
        catch {
            Start-Sleep -Seconds 2
        }
    }
    throw "$Name did not become ready at $Url within $TimeoutSeconds seconds. See logs under data/run."
}

function Test-TcpPortOpen([int]$Port) {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $pending = $client.BeginConnect('127.0.0.1', $Port, $null, $null)
        if (-not $pending.AsyncWaitHandle.WaitOne(500)) { return $false }
        $client.EndConnect($pending)
        return $true
    }
    catch { return $false }
    finally { $client.Close() }
}

function Start-ManagedProcess([string]$Name, [string]$DllPath, [string]$WorkingDirectory) {
    $safeName = $Name.ToLowerInvariant()
    $stdoutPath = Join-Path $RunDirectory "$safeName.out.log"
    $stderrPath = Join-Path $RunDirectory "$safeName.err.log"
    $process = Start-Process -FilePath 'dotnet' -ArgumentList ('"' + $DllPath + '"') `
        -WorkingDirectory $WorkingDirectory -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    return [pscustomobject]@{
        Name = $Name
        ProcessId = $process.Id
        DllPath = [IO.Path]::GetFullPath($DllPath)
        StdoutPath = $stdoutPath
        StderrPath = $stderrPath
    }
}

$ApiPort = [int](Get-EnvFileSetting 'API_PORT' '6224')
$WorkerPort = [int](Get-EnvFileSetting 'WORKER_PORT' '6225')
$UiPort = [int](Get-EnvFileSetting 'UI_PORT' '3101')
$KeycloakPort = [int](Get-EnvFileSetting 'KEYCLOAK_PORT' '8180')
$ApiUrl = "http://localhost:$ApiPort"
$WorkerUrl = "http://localhost:$WorkerPort"
$UiUrl = "http://localhost:$UiPort"

if ($RemoveVolumes -and -not $Stop) {
    throw '-RemoveVolumes only applies together with -Stop.'
}
if ($K8sDemo -and -not $Local) {
    throw '-K8sDemo only applies together with -Local.'
}
if (-not [string]::IsNullOrWhiteSpace($KubernetesBaseUrl)) {
    if (-not $K8sDemo) { throw '-KubernetesBaseUrl requires -K8sDemo in local mode.' }
    if ($KubernetesBaseUrl -notmatch '^https?://') { throw '-KubernetesBaseUrl must be an http(s) URL.' }
}

if ($Stop) {
    Stop-ManagedProcesses
    if (-not (Test-DockerEngine)) {
        if (-not $Local) { Write-Host 'Docker engine is not available; no containers were stopped.' }
        return
    }

    if ($RemoveVolumes) {
        Invoke-Compose 'Removing the Compose stack and its data volumes' @('--profile', 'app', 'down', '--volumes')
    }
    elseif ($Local -and -not $StopInfrastructure) {
        # Local mode owns only the host API/worker; leave dependencies running by default.
        Write-Host 'Stopped API, worker and UI. Docker dependencies are still running.'
    }
    else {
        Invoke-Compose 'Stopping the Compose stack' @('--profile', 'app', 'down')
    }
    return
}

if ($Local) {
    if (Test-Path -LiteralPath $ProcessFile) {
        throw 'A managed API/worker/UI launch is already recorded. Run .\run.ps1 -Stop first.'
    }

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET 10 SDK is required.' }
    if (-not $SkipInfrastructure) {
        if (-not (Test-DockerEngine)) { throw 'Docker Compose is required. Install Docker Desktop and start its Linux container engine.' }
        # api/worker are behind the "app" profile, so this starts dependencies only.
        Invoke-Compose 'Starting infrastructure' @('up', '-d')

        $databaseReady = $false
        $deadline = [DateTime]::UtcNow.AddSeconds($ReadyTimeoutSeconds)
        while (-not $databaseReady -and [DateTime]::UtcNow -lt $deadline) {
            $databaseReady = Test-Compose @('exec', '-T', 'postgres', 'pg_isready', '-U', 'knowledge', '-d', 'knowledge')
            if (-not $databaseReady) { Start-Sleep -Seconds 2 }
        }
        if (-not $databaseReady) { throw 'PostgreSQL did not become ready. Check `docker compose logs postgres`.' }
        Wait-Http 'http://localhost:6433/readyz' 'Qdrant' $ReadyTimeoutSeconds
        Wait-Http 'http://localhost:8097/health' 'BGE embedding service' $ReadyTimeoutSeconds
    }

    $modelSettings = Get-OpenCodeSettings
    if (-not $SkipBuild) {
        & dotnet build (Join-Path $ProjectRoot 'EnterpriseKnowledgeAgent.sln') --configuration Release
        Assert-NativeSuccess 'Building EnterpriseKnowledgeAgent'
    }

    if (-not $SkipMigration) {
        & dotnet ef --version *> $null
        if ($LASTEXITCODE -ne 0) {
            throw 'The EF CLI is missing. Install it with: dotnet tool install --global dotnet-ef --version 10.0.4'
        }
        & dotnet ef database update --project (Join-Path $ProjectRoot 'src/KnowledgeAgent.Infrastructure') `
            --startup-project (Join-Path $ProjectRoot 'src/KnowledgeAgent.Infrastructure')
        Assert-NativeSuccess 'Applying database migrations'
    }

    New-Item -ItemType Directory -Force -Path $RunDirectory | Out-Null
    $apiDll = Join-Path $ProjectRoot 'src/KnowledgeAgent.Api/bin/Release/net10.0/KnowledgeAgent.Api.dll'
    $workerDll = Join-Path $ProjectRoot 'src/KnowledgeAgent.Worker/bin/Release/net10.0/KnowledgeAgent.Worker.dll'
    $uiDll = Join-Path $ProjectRoot 'src/KnowledgeAgent.Ui/bin/Release/net10.0/KnowledgeAgent.Ui.dll'
    if (-not (Test-Path -LiteralPath $apiDll) -or -not (Test-Path -LiteralPath $workerDll) -or -not (Test-Path -LiteralPath $uiDll)) {
        throw 'Release assemblies are missing. Run without -SkipBuild.'
    }
    foreach ($port in @($ApiPort, $WorkerPort, $UiPort)) {
        if (Test-TcpPortOpen $port) { throw "Port $port is already in use. Stop the existing service before launching this workspace." }
    }

    $oldModel = $env:OpenCode__Model
    $oldAllowedModel = $env:OpenCode__AllowedModels__0
    $oldExecutable = $env:OpenCode__Executable
    $oldStorageRoot = $env:Storage__RootPath
    $oldApiUrls = $env:ASPNETCORE_URLS
    $oldWorkerUrl = $env:Worker__MetricsUrl
    $oldAspNetEnvironment = $env:ASPNETCORE_ENVIRONMENT
    $oldDotNetEnvironment = $env:DOTNET_ENVIRONMENT
    $oldAutoMigrate = $env:Database__AutoMigrate
    $oldUiAuthority = $env:Ui__Authority
    $oldUiMetadata = $env:Ui__MetadataAddress
    $oldUiClientId = $env:Ui__ClientId
    $oldUiApiBaseUrl = $env:Ui__ApiBaseUrl
    $oldUiRequireHttps = $env:Ui__RequireHttpsMetadata
    $oldDataProtectionKeys = $env:DataProtection__KeysPath
    $oldConnectionString = $env:ConnectionStrings__Knowledge
    $oldAuthRequireHttps = $env:Authentication__RequireHttpsMetadata
    $oldDemoEnvironment = @{}
    $started = @()
    try {
        if ($K8sDemo) {
            $demoEnvironment = Read-K8sDemoSettings
            if (-not [string]::IsNullOrWhiteSpace($KubernetesBaseUrl)) {
                # Local verification only: point the app at a controlled fixture while keeping the
                # demo namespace, token, CA and approval policy from infrastructure/.env.k8s-demo.
                $demoEnvironment['Integrations__Kubernetes__BaseUrl'] = "$($KubernetesBaseUrl.TrimEnd('/'))/"
            }
            foreach ($name in $demoEnvironment.Keys) {
                $oldDemoEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
                [Environment]::SetEnvironmentVariable($name, $demoEnvironment[$name])
            }
        }
        $env:OpenCode__Model = $modelSettings.Model
        # Host mode: the explicitly configured model is the first entry of the deployment allow-list.
        # A second approved model can be supplied with OpenCode__AllowedModels__1.
        $env:OpenCode__AllowedModels__0 = $modelSettings.Model
        $env:OpenCode__Executable = $modelSettings.Executable
        # Host mode reaches the Compose PostgreSQL through its published loopback port (5433).
        $postgresPassword = Get-EnvFileSetting 'POSTGRES_PASSWORD' 'local-development-only'
        $env:ConnectionStrings__Knowledge = "Host=localhost;Port=5433;Database=knowledge;Username=knowledge;Password=$postgresPassword"
        $env:Authentication__RequireHttpsMetadata = 'false'
        # The hosts run from bin/Release, so a relative Storage:RootPath would resolve under
        # each host's bin directory. Use one absolute root so the API and worker share files.
        New-Item -ItemType Directory -Force -Path $DocumentRoot | Out-Null
        $env:Storage__RootPath = $DocumentRoot
        $env:ASPNETCORE_ENVIRONMENT = 'Development'
        $env:DOTNET_ENVIRONMENT = 'Development'
        $env:Database__AutoMigrate = 'false'
        $env:ASPNETCORE_URLS = $ApiUrl
        $env:Worker__MetricsUrl = $WorkerUrl
        $started += Start-ManagedProcess 'API' $apiDll (Split-Path -Parent $apiDll)
        Remove-Item Env:ASPNETCORE_URLS -ErrorAction SilentlyContinue
        $started += Start-ManagedProcess 'Worker' $workerDll (Split-Path -Parent $workerDll)
        $env:Ui__Authority = "http://localhost:$KeycloakPort/realms/knowledge-agent"
        $env:Ui__MetadataAddress = ''
        $env:Ui__ClientId = 'knowledge-ui'
        $env:Ui__ApiBaseUrl = $ApiUrl
        $env:Ui__RequireHttpsMetadata = 'false'
        $env:DataProtection__KeysPath = Join-Path $ProjectRoot 'data/keys'
        $env:ASPNETCORE_URLS = $UiUrl
        $started += Start-ManagedProcess 'UI' $uiDll (Split-Path -Parent $uiDll)
    }
    catch {
        foreach ($entry in $started) { Stop-Process -Id $entry.ProcessId -Force -ErrorAction SilentlyContinue }
        throw
    }
    finally {
        if ($null -eq $oldModel) { Remove-Item Env:OpenCode__Model -ErrorAction SilentlyContinue } else { $env:OpenCode__Model = $oldModel }
        if ($null -eq $oldAllowedModel) { Remove-Item Env:OpenCode__AllowedModels__0 -ErrorAction SilentlyContinue } else { $env:OpenCode__AllowedModels__0 = $oldAllowedModel }
        if ($null -eq $oldExecutable) { Remove-Item Env:OpenCode__Executable -ErrorAction SilentlyContinue } else { $env:OpenCode__Executable = $oldExecutable }
        if ($null -eq $oldStorageRoot) { Remove-Item Env:Storage__RootPath -ErrorAction SilentlyContinue } else { $env:Storage__RootPath = $oldStorageRoot }
        if ($null -eq $oldApiUrls) { Remove-Item Env:ASPNETCORE_URLS -ErrorAction SilentlyContinue } else { $env:ASPNETCORE_URLS = $oldApiUrls }
        if ($null -eq $oldWorkerUrl) { Remove-Item Env:Worker__MetricsUrl -ErrorAction SilentlyContinue } else { $env:Worker__MetricsUrl = $oldWorkerUrl }
        if ($null -eq $oldAspNetEnvironment) { Remove-Item Env:ASPNETCORE_ENVIRONMENT -ErrorAction SilentlyContinue } else { $env:ASPNETCORE_ENVIRONMENT = $oldAspNetEnvironment }
        if ($null -eq $oldDotNetEnvironment) { Remove-Item Env:DOTNET_ENVIRONMENT -ErrorAction SilentlyContinue } else { $env:DOTNET_ENVIRONMENT = $oldDotNetEnvironment }
        if ($null -eq $oldAutoMigrate) { Remove-Item Env:Database__AutoMigrate -ErrorAction SilentlyContinue } else { $env:Database__AutoMigrate = $oldAutoMigrate }
        if ($null -eq $oldUiAuthority) { Remove-Item Env:Ui__Authority -ErrorAction SilentlyContinue } else { $env:Ui__Authority = $oldUiAuthority }
        if ($null -eq $oldUiMetadata) { Remove-Item Env:Ui__MetadataAddress -ErrorAction SilentlyContinue } else { $env:Ui__MetadataAddress = $oldUiMetadata }
        if ($null -eq $oldUiClientId) { Remove-Item Env:Ui__ClientId -ErrorAction SilentlyContinue } else { $env:Ui__ClientId = $oldUiClientId }
        if ($null -eq $oldUiApiBaseUrl) { Remove-Item Env:Ui__ApiBaseUrl -ErrorAction SilentlyContinue } else { $env:Ui__ApiBaseUrl = $oldUiApiBaseUrl }
        if ($null -eq $oldUiRequireHttps) { Remove-Item Env:Ui__RequireHttpsMetadata -ErrorAction SilentlyContinue } else { $env:Ui__RequireHttpsMetadata = $oldUiRequireHttps }
        if ($null -eq $oldDataProtectionKeys) { Remove-Item Env:DataProtection__KeysPath -ErrorAction SilentlyContinue } else { $env:DataProtection__KeysPath = $oldDataProtectionKeys }
        if ($null -eq $oldConnectionString) { Remove-Item Env:ConnectionStrings__Knowledge -ErrorAction SilentlyContinue } else { $env:ConnectionStrings__Knowledge = $oldConnectionString }
        if ($null -eq $oldAuthRequireHttps) { Remove-Item Env:Authentication__RequireHttpsMetadata -ErrorAction SilentlyContinue } else { $env:Authentication__RequireHttpsMetadata = $oldAuthRequireHttps }
        foreach ($name in $oldDemoEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $oldDemoEnvironment[$name])
        }
    }

    $started | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ProcessFile -Encoding UTF8
    try {
        Wait-Http "$ApiUrl/health/ready" 'API' $ReadyTimeoutSeconds $started[0].ProcessId $started[0].StderrPath
        Wait-Http "$WorkerUrl/health/ready" 'Worker' $ReadyTimeoutSeconds $started[1].ProcessId $started[1].StderrPath
        Wait-Http "$UiUrl/health/live" 'UI' $ReadyTimeoutSeconds $started[2].ProcessId $started[2].StderrPath
    }
    catch {
        Stop-ManagedProcesses
        throw
    }

    Write-Host ''
    Write-Host 'KnowledgeAgent is ready (host mode).' -ForegroundColor Green
    Write-Host "UI:     $UiUrl"
    Write-Host "API:    $ApiUrl"
    Write-Host "Worker: $WorkerUrl"
    Write-Host "Logs:   $RunDirectory"
    if ($K8sDemo) { Write-Host 'Kubernetes demo: enabled (live sample health and deployment context; admin approval bounded to payments-api).' }
    Write-Host 'Stop the host processes with: .\run.ps1 -Stop'
    Write-Host 'Stop them and Docker dependencies with: .\run.ps1 -Stop -StopInfrastructure'
    return
}

# ---------- default: build and run the whole stack in containers ----------
if ($SkipInfrastructure) {
    throw '-SkipInfrastructure only applies to -Local. Containers always start their dependencies.'
}
if (-not (Test-DockerEngine)) {
    throw 'Docker is not running. Install Docker Desktop and start its Linux container engine, then retry.'
}

$stackRunning = Test-ComposeStackRunning
if (-not $stackRunning) {
    foreach ($port in @($ApiPort, $WorkerPort, $UiPort)) {
        if (Test-TcpPortOpen $port) {
            throw "Port $port is already in use. Stop the host-mode processes with '.\run.ps1 -Stop' and retry."
        }
    }
}

$oldModel = $env:OPENCODE_MODEL
$oldModelArg = $env:OpenCode__Model
$oldAutoMigrate = $env:DATABASE_AUTO_MIGRATE
try {
    if (-not [string]::IsNullOrWhiteSpace($OpenCodeModel)) {
        $env:OPENCODE_MODEL = $OpenCodeModel
    }
    elseif (-not [string]::IsNullOrWhiteSpace($oldModelArg)) {
        # Accept the host-mode variable as a fallback so both modes name the model the same way.
        $env:OPENCODE_MODEL = $oldModelArg
    }
    elseif ([string]::IsNullOrWhiteSpace($oldModel)) {
        $configuredModel = Get-ConfiguredOpenCodeModel
        if (-not [string]::IsNullOrWhiteSpace($configuredModel)) {
            $env:OPENCODE_MODEL = $configuredModel
        }
    }
    # Compose defaults to applying migrations; only override when the user explicitly skips them.
    if ($SkipMigration) { $env:DATABASE_AUTO_MIGRATE = 'false' }

    if (-not $SkipBuild) {
        Invoke-Compose 'Building application images' @('--profile', 'app', 'build')
    }
    Invoke-Compose 'Starting the Compose stack' @('--profile', 'app', 'up', '-d', '--remove-orphans')
}
finally {
    if ($null -eq $oldModel) { Remove-Item Env:OPENCODE_MODEL -ErrorAction SilentlyContinue } else { $env:OPENCODE_MODEL = $oldModel }
    if ($null -eq $oldAutoMigrate) { Remove-Item Env:DATABASE_AUTO_MIGRATE -ErrorAction SilentlyContinue } else { $env:DATABASE_AUTO_MIGRATE = $oldAutoMigrate }
}

Wait-Http "$ApiUrl/health/ready" 'API container' $ReadyTimeoutSeconds
Wait-Http "$WorkerUrl/health/ready" 'Worker container' $ReadyTimeoutSeconds
Wait-Http "$UiUrl/health/live" 'UI container' $ReadyTimeoutSeconds

Write-Host ''
Write-Host 'KnowledgeAgent is ready (containers).' -ForegroundColor Green
Write-Host "UI:         $UiUrl"
Write-Host "API:        $ApiUrl"
Write-Host "Worker:     $WorkerUrl"
Write-Host "Keycloak:   http://localhost:$KeycloakPort"
Write-Host 'Prometheus: http://localhost:9190'
Write-Host 'Grafana:    http://localhost:3100'
Write-Host 'Stop the stack with: .\run.ps1 -Stop'
Write-Host 'Stop and delete its data volumes with: .\run.ps1 -Stop -RemoveVolumes'
