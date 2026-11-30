#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$HarnessRoot,
    [Parameter(Mandatory)][string]$Principal,
    [Parameter(Mandatory)][string]$Research,
    [Parameter(Mandatory)][string]$Extract,
    [string]$Endpoint='http://127.0.0.1:11434/v1',
    [ValidateRange(1,3600)][int]$Seconds=180,
    [ValidateRange(1,10000)][int]$Requests=16,
    [ValidateRange(1,10000000)][int]$Tokens=16000,
    [ValidateRange(0,10000)][int]$Delegations=4,
    [ValidateSet('operational','behavioral','full')][string]$Capture='operational',
    [string]$Executable=(Join-Path $PSScriptRoot '../publish/IronPrompt.exe')
)
$ErrorActionPreference='Stop'
$root=(Resolve-Path $HarnessRoot).Path
$exe=(Resolve-Path $Executable).Path
if (!(Test-Path (Join-Path $root 'agent_harness/chat_bridge.py'))) { throw 'Use the chat bridge revision of Agent Harness.' }
$null=Get-Command pwsh -ErrorAction Stop
$null=Get-Command uv -ErrorAction Stop
$values=@{ ROOT=$root; PRINCIPAL=$Principal; RESEARCH=$Research; EXTRACT=$Extract; SECONDS="$Seconds"; REQUESTS="$Requests"; TOKENS="$Tokens"; DELEGATIONS="$Delegations"; CAPTURE=$Capture; ENDPOINT=$Endpoint }
$previous=@{}
try {
    foreach ($key in $values.Keys) {
        $name="IRONPROMPT_HARNESS_$key"
        $previous[$name]=[Environment]::GetEnvironmentVariable($name,'Process')
        [Environment]::SetEnvironmentVariable($name,$values[$key],'Process')
    }
    Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) -Wait
} finally {
    foreach ($name in $previous.Keys) { [Environment]::SetEnvironmentVariable($name,$previous[$name],'Process') }
}
