[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('up', 'status', 'verify', 'degrade', 'recover', 'stop', 'down')]
    [string]$Action = 'status'
)

# Optional local Kubernetes demo helper. It only creates, inspects, verifies, stops or deletes the
# dedicated kind cluster named knowledge-agent-k8s-demo and its generated credentials file
# infrastructure/.env.k8s-demo. It never touches the Compose stack, its volumes or other clusters.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$ProjectRoot = Split-Path -Parent $PSScriptRoot
$ClusterName = 'knowledge-agent-k8s-demo'
$Namespace = 'knowledge-agent-demo'
$DeploymentName = 'payments-api'
$ServiceAccount = 'knowledge-agent-scaler'
$KindConfig = Join-Path $ProjectRoot 'infrastructure/kubernetes/kind-cluster.yaml'
$Manifest = Join-Path $ProjectRoot 'infrastructure/kubernetes/demo-workload.yaml'
$SampleSource = Join-Path $ProjectRoot 'infrastructure/kubernetes/sample-service'
$SampleImage = 'knowledge-agent-demo/payments-api:1.0.0'
$EnvFile = Join-Path $ProjectRoot 'infrastructure/.env.k8s-demo'
$ComposeCommand = 'docker compose --env-file infrastructure/.env.k8s-demo -f infrastructure/docker-compose.yml -f infrastructure/docker-compose.k8s-demo.yml --profile app up -d --build api worker ui'

function Resolve-Tool([string]$Name, [string]$FallbackPath) {
    $command = Get-Command $Name -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    if (-not [string]::IsNullOrWhiteSpace($FallbackPath) -and (Test-Path -LiteralPath $FallbackPath)) {
        return $FallbackPath
    }
    throw "$Name was not found. Install it and put it on PATH, then retry. See docs/runbook.md."
}

$Kind = Resolve-Tool 'kind' (Join-Path $ProjectRoot 'data/tools/kind.exe')
$Kubectl = Resolve-Tool 'kubectl' ''
$Docker = Resolve-Tool 'docker' ''

function Invoke-Native([string]$FilePath, [string[]]$Arguments, [string]$Operation, [switch]$Capture) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $raw = & $FilePath @Arguments 2>&1
        $code = $LASTEXITCODE
        $output = @($raw | ForEach-Object { "$_" })
    }
    finally {
        $ErrorActionPreference = $previous
    }
    if ($code -ne 0) {
        $text = ($output -join [Environment]::NewLine).Trim()
        throw "$Operation failed with exit code ${code}. $text"
    }
    if ($Capture) { return ($output -join [Environment]::NewLine).Trim() }
    $output | ForEach-Object { Write-Host $_ }
}

function Get-ClusterNames {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $Kind get clusters 2>$null
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return @($output | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
}

function Test-DemoClusterExists {
    $clusters = Get-ClusterNames
    return ($clusters -contains $ClusterName)
}

function Assert-DockerEngine {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Docker info *> $null; $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = $previous }
    if ($code -ne 0) { throw 'Docker is not running. Start Docker Desktop with Linux containers and retry.' }
}

function Assert-DemoClusterRunning {
    if (-not (Test-DemoClusterExists)) {
        throw "The demo cluster '$ClusterName' does not exist. Run ./scripts/k8s-demo.ps1 up first."
    }
    $container = "$ClusterName-control-plane"
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $running = & $Docker inspect --format '{{.State.Running}}' $container 2>$null
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previous }
    if ($code -ne 0 -or "$running".Trim() -ne 'true') {
        throw "The demo cluster container '$container' is stopped. Start it with: docker start $container"
    }
}

function Get-EnvFileValues {
    if (-not (Test-Path -LiteralPath $EnvFile)) {
        throw "Missing $EnvFile. Run ./scripts/k8s-demo.ps1 up to generate the local demo credentials."
    }
    $values = @{}
    foreach ($line in Get-Content -LiteralPath $EnvFile) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -eq 0 -or $trimmed.StartsWith('#')) { continue }
        $parts = $trimmed.Split('=', 2)
        if ($parts.Count -eq 2) { $values[$parts[0].Trim()] = $parts[1].Trim() }
    }
    foreach ($required in @('K8S_DEMO_API_URL', 'K8S_DEMO_NAMESPACE', 'K8S_DEMO_TOKEN', 'K8S_DEMO_CA_DATA')) {
        if (-not $values.ContainsKey($required) -or [string]::IsNullOrWhiteSpace($values[$required])) {
            throw "The generated file $EnvFile is missing $required. Run ./scripts/k8s-demo.ps1 up again."
        }
    }
    return $values
}

function Write-DemoEnvFile([string]$ApiUrl, [string]$Token, [string]$CaData) {
    $lines = New-Object System.Collections.Generic.List[string]
    $existing = Join-Path $ProjectRoot 'infrastructure/.env'
    if (Test-Path -LiteralPath $existing) {
        foreach ($line in Get-Content -LiteralPath $existing) {
            if ($line -match '^\s*K8S_DEMO_') { continue }
            $lines.Add($line)
        }
    }
    $lines.Add('# Generated by scripts/k8s-demo.ps1 for the optional local kind demo. Never commit this file.')
    $lines.Add("K8S_DEMO_API_URL=$ApiUrl")
    $lines.Add("K8S_DEMO_NAMESPACE=$Namespace")
    $lines.Add("K8S_DEMO_TOKEN=$Token")
    $lines.Add("K8S_DEMO_CA_DATA=$CaData")
    $content = ($lines -join "`n") + "`n"
    [IO.File]::WriteAllText($EnvFile, $content, (New-Object System.Text.UTF8Encoding($false)))
}

function Invoke-Up {
    Assert-DockerEngine
    if (-not (Test-DemoClusterExists)) {
        Write-Host "Creating kind cluster '$ClusterName' on https://127.0.0.1:16443 ..."
        Invoke-Native $Kind @('create', 'cluster', '--name', $ClusterName, '--config', $KindConfig, '--wait', '180s') 'Creating the demo cluster'
    }
    else {
        Write-Host "Reusing existing kind cluster '$ClusterName'."
    }

    Write-Host "Building the local sample service image $SampleImage ..."
    Invoke-Native $Docker @('build', '-t', $SampleImage, $SampleSource) 'Building the sample service image'
    Invoke-Native $Kind @('load', 'docker-image', $SampleImage, '--name', $ClusterName) 'Loading the sample service image into the demo cluster'

    Invoke-Native $Kubectl @('config', 'use-context', "kind-$ClusterName") 'Selecting the demo cluster context' | Out-Null
    Invoke-Native $Kubectl @('apply', '-f', $Manifest) 'Applying the demo namespace, service account, role and workload'
    Invoke-Native $Kubectl @('--namespace', $Namespace, 'rollout', 'status', "deployment/$DeploymentName", '--timeout=180s') 'Waiting for the demo deployment'
    Wait-DemoHealth 60

    $token = Invoke-Native $Kubectl @('--namespace', $Namespace, 'create', 'token', $ServiceAccount, '--duration=8h') 'Creating a short-lived service account token' -Capture
    $caData = Invoke-Native $Kubectl @('config', 'view', '--raw', '--minify', '-o', 'jsonpath={.clusters[0].cluster.certificate-authority-data}') 'Reading the cluster certificate authority' -Capture
    if ([string]::IsNullOrWhiteSpace($token) -or [string]::IsNullOrWhiteSpace($caData)) {
        throw 'Could not read the demo token or cluster CA. Make sure the kind context is selected.'
    }
    Write-DemoEnvFile 'https://host.docker.internal:16443' $token $caData

    Write-Host ''
    Write-Host "Kubernetes demo cluster '$ClusterName' is ready." -ForegroundColor Green
    Write-Host "Namespace: $Namespace   Deployment: $DeploymentName   Service account: $ServiceAccount"
    Write-Host "Sample service image: $SampleImage (built from infrastructure/kubernetes/sample-service)"
    Write-Host "Generated local credentials: infrastructure/.env.k8s-demo (gitignored; token expires in 8 hours)."
    Write-Host ''
    Write-Host 'Start the app with the optional overlay:'
    Write-Host "  $ComposeCommand"
    Write-Host ''
    Write-Host 'Other commands:'
    Write-Host '  ./scripts/k8s-demo.ps1 status   # inspect the demo deployment and pods'
    Write-Host '  ./scripts/k8s-demo.ps1 verify   # check RBAC and run the opt-in live cluster tests'
    Write-Host '  ./scripts/k8s-demo.ps1 degrade  # simulate degraded sample service state (admin kubectl only)'
    Write-Host '  ./scripts/k8s-demo.ps1 recover  # restore healthy sample service state'
    Write-Host '  ./scripts/k8s-demo.ps1 stop     # stop only the demo cluster container (data kept)'
    Write-Host '  ./scripts/k8s-demo.ps1 down     # delete only the demo cluster and generated credentials'
}

function Invoke-Status {
    if (-not (Test-DemoClusterExists)) {
        Write-Host "The demo cluster '$ClusterName' does not exist. Run ./scripts/k8s-demo.ps1 up to create it."
        return
    }
    Assert-DemoClusterRunning
    Invoke-Native $Kubectl @('config', 'use-context', "kind-$ClusterName") 'Selecting the demo cluster context' | Out-Null
    Write-Host "Context: kind-$ClusterName"
    Invoke-Native $Kubectl @('--namespace', $Namespace, 'get', 'deployment', $DeploymentName, '-o', 'wide') 'Reading the demo deployment'
    Invoke-Native $Kubectl @('--namespace', $Namespace, 'get', 'pods', '-o', 'wide') 'Reading the demo pods'
    Invoke-Native $Kubectl @('--namespace', $Namespace, 'get', 'service', $DeploymentName, '-o', 'wide') 'Reading the demo service'
    Write-Host "Sample service live status: http://127.0.0.1:18080/status   readiness: http://127.0.0.1:18080/readyz"
    Write-Host "Sample service health/status via port-forward: kubectl -n $Namespace port-forward service/$DeploymentName 8080:80   then open http://localhost:8080/status"
    if (Test-Path -LiteralPath $EnvFile) {
        Write-Host "Generated credentials: infrastructure/.env.k8s-demo (run ./scripts/k8s-demo.ps1 up again to refresh the token)."
        Write-Host "App overlay command: $ComposeCommand"
    }
    else {
        Write-Host 'No generated credentials file is present. Run ./scripts/k8s-demo.ps1 up to create one.'
    }
}

function Test-CanI([string]$Verb, [string]$Resource, [string]$TargetNamespace, [string]$Subresource = '') {
    $arguments = @('auth', 'can-i', $Verb, $Resource, '--namespace', $TargetNamespace,
        "--as=system:serviceaccount:${Namespace}:${ServiceAccount}")
    if ($Subresource -ne '') { $arguments += "--subresource=$Subresource" }
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $Kubectl @arguments 2>&1
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previous }
    $text = ($output | Out-String).Trim()
    return @{ Allowed = ($code -eq 0 -and $text -match '^yes$'); Output = $text }
}

function Assert-CanI([string]$Verb, [string]$Resource, [string]$TargetNamespace, [bool]$Expected, [string]$Subresource = '') {
    $result = Test-CanI $Verb $Resource $TargetNamespace $Subresource
    $observed = if ($result.Allowed) { 'yes' } else { 'no' }
    $expectation = if ($Expected) { 'yes' } else { 'no' }
    $label = if ($Subresource -ne '') { "$Verb $Resource/$Subresource" } else { "$Verb $Resource" }
    Write-Host "  can-i $label in $TargetNamespace`: $observed (expected $expectation)"
    if ($observed -ne $expectation) {
        throw "Service account permission check failed: $label in $TargetNamespace returned $observed."
    }
}

function Invoke-Verify {
    Assert-DemoClusterRunning
    Invoke-Native $Kubectl @('config', 'use-context', "kind-$ClusterName") 'Selecting the demo cluster context' | Out-Null
    $values = Get-EnvFileValues

    Write-Host 'Checking effective permissions of the dedicated service account ...'
    Assert-CanI 'list' 'deployments' $Namespace $true
    Assert-CanI 'get' 'deployments' $Namespace $true
    Assert-CanI 'get' 'deployments' $Namespace $true 'scale'
    Assert-CanI 'patch' 'deployments' $Namespace $true 'scale'
    Assert-CanI 'update' 'deployments' $Namespace $true 'scale'
    Assert-CanI 'delete' 'deployments' $Namespace $false
    Assert-CanI 'patch' 'deployments' $Namespace $false
    Assert-CanI 'create' 'pods' $Namespace $false
    Assert-CanI 'get' 'secrets' $Namespace $false
    Assert-CanI 'list' 'deployments' 'default' $false
    Assert-CanI 'patch' 'deployments' 'default' $false 'scale'

    Write-Host 'Running opt-in live Kubernetes tests against the demo cluster ...'
    $envNames = @{
        KNOWLEDGE_AGENT_LIVE_K8S_BASEURL = ($values['K8S_DEMO_API_URL'] -replace 'host.docker.internal', '127.0.0.1')
        KNOWLEDGE_AGENT_LIVE_K8S_NAMESPACE = $values['K8S_DEMO_NAMESPACE']
        KNOWLEDGE_AGENT_LIVE_K8S_TOKEN = $values['K8S_DEMO_TOKEN']
        KNOWLEDGE_AGENT_LIVE_K8S_CA_DATA = $values['K8S_DEMO_CA_DATA']
        KNOWLEDGE_AGENT_LIVE_K8S_MAX_REPLICAS = '4'
        KNOWLEDGE_AGENT_LIVE_K8S_HEALTH_URL = 'http://127.0.0.1:18080/'
    }
    $previous = @{}
    foreach ($name in $envNames.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $envNames[$name])
    }
    try {
        $testProject = Join-Path $ProjectRoot 'tests/KnowledgeAgent.IntegrationTests/KnowledgeAgent.IntegrationTests.csproj'
        Invoke-Native 'dotnet' @('test', $testProject, '-c', 'Release', '--nologo', '--filter', 'Category=LiveKubernetes') 'Running live Kubernetes tests'
    }
    finally {
        foreach ($name in $envNames.Keys) {
            [Environment]::SetEnvironmentVariable($name, $previous[$name])
        }
    }
    Write-Host 'Live Kubernetes checks passed.' -ForegroundColor Green
}

function Wait-DemoHealth([int]$TimeoutSeconds = 60) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        try {
            $response = Invoke-RestMethod -Uri 'http://127.0.0.1:18080/readyz' -Method Get -TimeoutSec 2
            if ($response.ready -eq $true) { return }
        }
        catch { }
        Start-Sleep -Milliseconds 500
    }
    throw 'The sample service did not answer on http://127.0.0.1:18080/readyz. Check the demo cluster and deployment.'
}

function Invoke-SimulateState([string]$State) {
    Assert-DemoClusterRunning
    Invoke-Native $Kubectl @('config', 'use-context', "kind-$ClusterName") 'Selecting the demo cluster context' | Out-Null
    # This uses the operator's kubectl identity, not the agent service account. The agent's role
    # still cannot patch the deployment; it can only read deployments and patch deployments/scale.
    Invoke-Native $Kubectl @('--namespace', $Namespace, 'set', 'env', "deployment/$DeploymentName", "SIMULATED_STATE=$State") 'Updating the simulated sample service state'
    Invoke-Native $Kubectl @('--namespace', $Namespace, 'rollout', 'status', "deployment/$DeploymentName", '--timeout=180s') 'Waiting for the demo deployment'
    Wait-DemoHealth 60
    $status = Invoke-RestMethod -Uri 'http://127.0.0.1:18080/status' -Method Get -TimeoutSec 5
    Write-Host "Sample service simulated state: $($status.simulatedState); reported status: $($status.status)" -ForegroundColor Green
    Write-Host 'This state applies only to the disposable knowledge-agent-demo workload.'
}

function Invoke-Stop {
    $container = "$ClusterName-control-plane"
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $labelsJson = & $Docker inspect --format '{{json .Config.Labels}}' $container 2>$null
        $code = $LASTEXITCODE
        $running = & $Docker inspect --format '{{.State.Running}}' $container 2>$null
    }
    finally { $ErrorActionPreference = $previous }
    if ($code -ne 0) {
        Write-Host "The demo cluster container '$container' does not exist."
        return
    }
    $label = ''
    try {
        $labels = ($labelsJson -join '') | ConvertFrom-Json
        if ($labels -and $labels.PSObject.Properties['io.x-k8s.kind.cluster']) {
            $label = [string]$labels.'io.x-k8s.kind.cluster'
        }
    }
    catch { $label = '' }
    if ($label -ne $ClusterName) {
        throw "Container '$container' is not labelled as the demo cluster. Refusing to stop it."
    }
    if ("$running".Trim() -eq 'true') {
        Invoke-Native $Docker @('stop', $container) 'Stopping the demo cluster container'
    }
    else {
        Write-Host "The demo cluster container '$container' is already stopped."
    }
    Write-Host "Restart it with: docker start $container"
    Write-Host 'The Compose stack and its volumes were not touched.'
}

function Invoke-Down {
    if (Test-DemoClusterExists) {
        Invoke-Native $Kind @('delete', 'cluster', '--name', $ClusterName) 'Deleting the demo cluster'
    }
    else {
        Write-Host "The demo cluster '$ClusterName' does not exist; nothing to delete."
    }
    if (Test-Path -LiteralPath $EnvFile) {
        Remove-Item -LiteralPath $EnvFile -Force
        Write-Host 'Removed the generated local demo credentials file infrastructure/.env.k8s-demo.'
    }
    Write-Host 'Only the optional demo cluster and its generated credentials were removed.'
    Write-Host "The local Docker image $SampleImage remains cached on this machine."
    Write-Host 'The default Compose stack and its data volumes were not touched.'
    Write-Host 'If the app is still running with the Kubernetes overlay, restart it without the overlay: .\run.ps1'
}

switch ($Action) {
    'up' { Invoke-Up }
    'status' { Invoke-Status }
    'verify' { Invoke-Verify }
    'degrade' { Invoke-SimulateState 'degraded' }
    'recover' { Invoke-SimulateState 'healthy' }
    'stop' { Invoke-Stop }
    'down' { Invoke-Down }
}
