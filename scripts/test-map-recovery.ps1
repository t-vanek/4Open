# Exercise migration 062 in a disposable database, never on a player's login.
param([string]$Container = '4open-mssql')
$ErrorActionPreference = 'Stop'
$db = 'MapRecoveryTest_' + [Guid]::NewGuid().ToString('N')
function Invoke-RecoverySql([string]$Query) {
    $Query | docker exec -i $Container /bin/bash -c '/opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -d master'
    if ($LASTEXITCODE) { throw 'Map recovery SQL test failed' }
}
$migration = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../Database/migrations/062_map_recovery.sql')
$migration = $migration.Replace('USE [TGlobal_gsp];', "USE [$db];")
if (!$migration.StartsWith("USE [$db];") -or $migration.Contains('TGlobal_gsp')) { throw 'Unexpected migration database' }
Invoke-RecoverySql "CREATE DATABASE [$db]"
try {
    Invoke-RecoverySql @"
USE [$db];
CREATE TABLE dbo.TCURRENTUSER(dwKEY int IDENTITY PRIMARY KEY,dwUserID int UNIQUE,dwCharID int,
    bGroupID tinyint,bChannel tinyint,bLocked tinyint,dLoginDate datetime);
GO
$migration
$migration
SET NOCOUNT ON;
DECLARE @r int, @p binary(32)=CRYPT_GEN_RANDOM(32), @other binary(32)=CRYPT_GEN_RANDOM(32);
INSERT dbo.TCURRENTUSER VALUES(7,8,1,1,0,GETDATE());
EXEC @r=dbo.TMapProof 7,8,1,1,1,1,'local',@p,0;
IF @r<>0 THROW 51000,'Cannot register',1;
EXEC @r=dbo.TMapProof 7,8,1,1,1,1,'local',@p,1;
IF @r=0 THROW 51000,'Active session accepted',1;
EXEC dbo.TMapLeave 7,8,1,1,1;
IF NOT EXISTS(SELECT 1 FROM dbo.TCURRENTUSER WHERE bLocked=254) THROW 51000,'Not suspended',1;
EXEC @r=dbo.TMapProof 7,8,1,1,1,1,'local',@other,1;
IF @r=0 THROW 51000,'Wrong proof accepted',1;
EXEC @r=dbo.TMapProof 7,8,1,1,1,1,'foreign',@p,1;
IF @r=0 THROW 51000,'Wrong address accepted',1;
EXEC @r=dbo.TMapProof 7,8,1,1,2,1,'local',@p,1;
IF @r=0 THROW 51000,'Wrong server accepted',1;
EXEC @r=dbo.TMapProof 7,8,1,1,1,1,'local',@p,1;
IF @r<>0 OR NOT EXISTS(SELECT 1 FROM dbo.TCURRENTUSER WHERE bLocked=0) THROW 51000,'Resume failed',1;
EXEC dbo.TMapProof 7,8,1,1,1,1,'local',@other,0;
EXEC dbo.TMapLeave 7,8,1,1,1;
EXEC @r=dbo.TMapProof 7,8,1,1,1,1,'local',@p,1;
IF @r=0 THROW 51000,'Reused proof accepted',1;
UPDATE dbo.TMapRecovery SET ExpiresUtc=DATEADD(second,-1,SYSUTCDATETIME());
EXEC @r=dbo.TMapProof 7,8,1,1,1,1,'local',@other,1;
IF @r=0 THROW 51000,'Expired proof accepted',1;
EXEC dbo.TMapExpire;
IF EXISTS(SELECT 1 FROM dbo.TCURRENTUSER) OR EXISTS(SELECT 1 FROM dbo.TMapRecovery) THROW 51000,'Expiry failed',1;
INSERT dbo.TCURRENTUSER VALUES(7,8,1,1,0,GETDATE());
EXEC dbo.TMapProof 7,8,2,1,1,1,'local',@other,0;
EXEC dbo.TMapLeave 7,8,1,1,0;
IF NOT EXISTS(SELECT 1 FROM dbo.TCURRENTUSER WHERE dwKEY=2) THROW 51000,'Stale disconnect removed new login',1;
EXEC dbo.TMapLeave 7,8,2,1,0;
IF EXISTS(SELECT 1 FROM dbo.TCURRENTUSER) OR EXISTS(SELECT 1 FROM dbo.TMapRecovery) THROW 51000,'Logout failed',1;
PRINT 'Map recovery SQL checks passed';
"@
} finally {
    Invoke-RecoverySql "DROP DATABASE [$db]"
}
