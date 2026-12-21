param([ValidateSet('setup','agent','offline','online','restore')][string]$Phase)
$ErrorActionPreference = 'Stop'
$root = 'C:\SPBLab'
$bundle = "$root\bundle"
$stage = 'initialization'
function Invoke-Sql([string]$Query) {
    $db = New-Object Data.SqlClient.SqlConnection 'Server=lpc:SPB-SQL;Database=master;Integrated Security=true;Encrypt=true;TrustServerCertificate=true'
    try {
        $db.Open()
        $command = $db.CreateCommand()
        $command.CommandTimeout = 120
        $command.CommandText = $Query
        $command.ExecuteScalar()
    } finally { $db.Dispose() }
}
function Start-Installer($File, $Arguments) {
    $p = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru -Wait
    if ($p.ExitCode -notin @(0,3010)) { throw "Setup exit $($p.ExitCode)" }
}
try {
    $agent = $Phase -eq 'agent'
    $expected = if ($agent) { 'SPB-AGENT' } else { 'SPB-SQL' }
    if ($env:COMPUTERNAME -ne $expected -or !(Test-Path "$root\ready.json")) { throw 'Unexpected guest' }
    $report = @{ success = $false; machine = $expected; phase = $Phase }
    if ($Phase -in @('setup','agent')) {
        $stage = 'isolated-network'
        $nic = @(Get-NetAdapter | Where-Object Status -eq 'Up')
        if ($nic.Count -ne 1) { throw 'Expected one private interface' }
        $ip = if ($agent) { '192.168.77.20' } else { '192.168.77.10' }
        New-NetIPAddress -InterfaceIndex $nic[0].ifIndex -IPAddress $ip -PrefixLength 24 | Out-Null
        $deadline = (Get-Date).AddSeconds(45)
        while ((Get-NetIPAddress -IPAddress $ip).AddressState -ne 'Preferred') {
            if ((Get-Date) -ge $deadline) { throw 'Guest IP not ready' }
            Start-Sleep -Seconds 1
        }
        $password = [IO.File]::ReadAllText("$root\service.secret")
        $secure = ConvertTo-SecureString $password -AsPlainText -Force
        $user = New-LocalUser SPBService -Password $secure -PasswordNeverExpires
        if (!(Get-LocalGroupMember Users | Where-Object SID -eq $user.SID)) { Add-LocalGroupMember -Group Users -Member $user }
    }
    if ($Phase -eq 'setup') {
        $stage = 'extract-sql'
        Start-Installer "$bundle\express.exe" @('/x:C:\Engine','/q')
        $stage = 'install-sql'
        $owner = [Security.Principal.WindowsIdentity]::GetCurrent()
        Start-Installer 'C:\Engine\SETUP.EXE' @('/Q','/ACTION=Install','/FEATURES=SQLENGINE','/INSTANCENAME=MSSQLSERVER',
            ('/SQLSYSADMINACCOUNTS="' + $owner.Name + '"'),'/SQLSVCSTARTUPTYPE=Automatic','/TCPENABLED=1',
            '/NPENABLED=0','/UPDATEENABLED=False','/IACCEPTSQLSERVERLICENSETERMS')
        $stage = 'sql-certificate'
        $serviceName = 'MSSQLSERVER'
        $instance = 'MSSQLSERVER'
        $private = $root
        $instanceId = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL').$instance
        if (-not $instanceId) { throw 'The owned full SQL instance was not registered.' }
        $network = "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instanceId\MSSQLServer\SuperSocketNetLib"
        $serviceAccount = (Get-CimInstance Win32_Service -Filter "Name='$serviceName'").StartName
        $serviceSid = (New-Object Security.Principal.NTAccount $serviceAccount).Translate([Security.Principal.SecurityIdentifier])
        # Apply the key ACL through the certificate provider itself. Physical key
        # filenames differ by provider and must never be inferred from RSA wrappers.
        # https://learn.microsoft.com/powershell/module/pki/new-selfsignedcertificate#-securitydescriptor
        $keySecurity = New-Object Security.AccessControl.FileSecurity
        $keySecurity.SetOwner($owner.User); $keySecurity.SetAccessRuleProtection($true, $false)
        foreach ($sid in @($owner.User.Value,'S-1-5-18','S-1-5-32-544') | Select-Object -Unique) {
            $keySecurity.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule ((New-Object Security.Principal.SecurityIdentifier $sid),'FullControl','Allow')))
        }
        $keySecurity.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule ($serviceSid,'Read','Allow')))
        $certificate = New-SelfSignedCertificate -Subject ("CN=" + $env:COMPUTERNAME) -CertStoreLocation 'Cert:\LocalMachine\My' `
            -Provider 'Microsoft RSA SChannel Cryptographic Provider' -KeySpec KeyExchange -KeyLength 2048 -HashAlgorithm SHA256 `
            -TextExtension @("2.5.29.17={text}DNS=$env:COMPUTERNAME&DNS=localhost&IPAddress=127.0.0.1") `
            -SecurityDescriptor $keySecurity -Type SSLServerAuthentication -NotAfter (Get-Date).AddDays(2)
        if (-not $certificate.HasPrivateKey) { throw 'The owned SQL certificate has no private key.' }
        $public = Join-Path $private 'server.cer'; Export-Certificate -Cert $certificate -FilePath $public | Out-Null
        Set-ItemProperty $network Certificate $certificate.Thumbprint.ToLowerInvariant()
        Set-ItemProperty $network ForceEncryption 1
        $tcp = Join-Path $network 'Tcp'
        Set-ItemProperty $tcp ListenOnAllIPs 1
        Set-ItemProperty "$tcp\IPAll" TcpDynamicPorts ''
        Set-ItemProperty "$tcp\IPAll" TcpPort '1433'
        Restart-Service MSSQLSERVER -Force
        $stage = 'fixture'
        New-NetFirewallRule -DisplayName 'Owned SQL and SMB' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 1433,445 -RemoteAddress 192.168.77.20 | Out-Null
        foreach ($name in 'stage','return') {
            $folder = New-Item "C:\LabSql\$name" -ItemType Directory -Force
            & icacls.exe $folder.FullName /grant "${serviceAccount}:(OI)(CI)(M)" 'SPB-SQL\SPBService:(OI)(CI)(M)' | Out-Null
            if ($LASTEXITCODE) { throw 'Cannot grant fixture ACL' }
            New-SmbShare -Name "Lab$name" -Path $folder.FullName -ChangeAccess 'SPB-SQL\SPBService' -EncryptData $true | Out-Null
        }
        Invoke-Sql 'CREATE DATABASE LabSource'
        Invoke-Sql 'CREATE LOGIN [SPB-SQL\SPBService] FROM WINDOWS; GRANT CREATE ANY DATABASE TO [SPB-SQL\SPBService];'
        Invoke-Sql "USE LabSource; CREATE USER [SPB-SQL\SPBService] FOR LOGIN [SPB-SQL\SPBService]; ALTER ROLE db_backupoperator ADD MEMBER [SPB-SQL\SPBService]; CREATE TABLE dbo.fixture(id uniqueidentifier); INSERT dbo.fixture VALUES(NEWID());"
    } elseif ($Phase -in @('offline','online')) {
        $stage = 'validate-owned-instance'
        $setup = Get-Content "$root\setup.json" -Raw | ConvertFrom-Json
        if (!$setup.success -or $setup.machine -ne 'SPB-SQL' -or $setup.phase -ne 'setup' -or
            (Get-SmbShare LabStage).Path -ne 'C:\LabSql\stage') { throw 'Unexpected SQL fixture' }
        if (Get-ChildItem C:\LabSql\stage -Filter '*.bak') { throw 'Stale BAK during SQL outage test' }
        if ($Phase -eq 'offline') {
            $stage = 'stop-owned-sql'
            if ((Invoke-Sql 'SELECT COUNT(*) FROM LabSource.dbo.fixture') -ne 1) { throw 'Missing baseline' }
            Stop-Service MSSQLSERVER -Force
            if ((Get-Service MSSQLSERVER).Status -ne 'Stopped') { throw 'SQL did not stop' }
        } else {
            $stage = 'restart-owned-sql'
            if ((Get-Service MSSQLSERVER).Status -ne 'Stopped') { throw 'SQL restarted unexpectedly' }
            Start-Service MSSQLSERVER
            $deadline = (Get-Date).AddSeconds(90)
            do {
                try {
                    if ((Invoke-Sql "SELECT DATABASEPROPERTYEX('LabSource','Status')") -eq 'ONLINE') { break }
                } catch [System.Data.SqlClient.SqlException] { }
                if ((Get-Date) -gt $deadline) { throw 'LabSource did not come online' }
                Start-Sleep -Seconds 2
            } while ($true)
            # The baseline BAK must no longer satisfy the restore assertion.
            $stage = 'change-control-row'
            if ((Invoke-Sql 'UPDATE LabSource.dbo.fixture SET id=NEWID(); SELECT @@ROWCOUNT;') -ne 1) {
                throw 'Unexpected control row count'
            }
        }
        $report.sqlState = (Get-Service MSSQLSERVER).Status.ToString()
    } elseif ($agent) {
        $stage = 'agent-trust'
        Add-Content "$env:windir\System32\drivers\etc\hosts" "`r`n192.168.77.10 SPB-SQL" -Encoding ASCII
        Import-Certificate -FilePath "$root\server.cer" -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
        $stage = 'managed-command'
        $env:ONECBACKUP_NATIVE_SERVICE_TEST = '1'
        $start = New-Object Diagnostics.ProcessStartInfo
        $start.FileName = "$bundle\probe\WindowsAgentServiceSmoke.exe"
        $start.Arguments = "$bundle\agent\SPBackup.Agent.exe $root\results --remote-sql"
        $start.UseShellExecute = $false
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $process = [Diagnostics.Process]::Start($start)
        $process.StandardInput.Write($password)
        $process.StandardInput.Close()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(1800000)) { throw 'Agent deadline' }
        if ($process.ExitCode) {
            $report.exitCode = $process.ExitCode
            $diagnostic = ($stderr.Result.Trim() -split '\n')[-1]
            if ($diagnostic.StartsWith('{"type":')) { $report.probe = $diagnostic | ConvertFrom-Json }
            throw 'Service probe failed'
        }
        $receipt = ($stdout.Result.Trim() -split '\n')[-1] | ConvertFrom-Json
        $report.baseline = $receipt.baseline
        $report.failed = $receipt.failed
        $report.firstHash = $receipt.firstHash
        $report.sha256 = $receipt.sha256
        $report.run = $receipt.RunId
        $stage = 'return-delivered-copy'
        $credential = New-Object Management.Automation.PSCredential('SPB-SQL\SPBService',$secure)
        New-PSDrive -Name Lab -PSProvider FileSystem -Root '\\SPB-SQL\LabReturn' -Credential $credential | Out-Null
        Copy-Item "$root\results\delivered.bak" 'Lab:\delivered.bak'
    } else {
        $stage = 'restore'
        if (Get-ChildItem C:\LabSql\stage -Filter '*.bak') { throw 'Stale BAK' }
        $report.sha256 = (Get-FileHash C:\LabSql\return\delivered.bak -Algorithm SHA256).Hash
        Invoke-Sql "RESTORE DATABASE LabRestored FROM DISK=N'C:\LabSql\return\delivered.bak' WITH CHECKSUM, MOVE 'LabSource' TO 'C:\LabSql\return\restored.mdf', MOVE 'LabSource_log' TO 'C:\LabSql\return\restored.ldf'"
        $count = Invoke-Sql 'SELECT COUNT(*) FROM LabRestored.dbo.fixture r JOIN LabSource.dbo.fixture s ON r.id=s.id'
        if ($count -ne 1) { throw 'Restored data mismatch' }
        $report.rows = $count
    }
    $report.success = $true
} catch {
    $report.stage = $stage
    $report.line = $_.InvocationInfo.ScriptLineNumber
    $report.error = $_.Exception.GetType().Name
    $report.kind = $_.CategoryInfo.Reason
    $report.command = $_.InvocationInfo.MyCommand.Name
    if ($_.Exception.Message -match '^Setup exit -?\d+$') { $report.error = $_.Exception.Message }
}
[IO.File]::WriteAllText("$root\$Phase.tmp", ($report | ConvertTo-Json -Compress -Depth 5))
[IO.File]::Move("$root\$Phase.tmp", "$root\$Phase.json")
