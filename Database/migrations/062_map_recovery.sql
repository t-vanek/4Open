USE [TGlobal_gsp];
GO
-- Only the digest is stored. Keep the original identity key. Use a distinct suspended
-- lock value (254), rejected by both MapEntryStore and the existing TEnterServer.
IF OBJECT_ID('dbo.TMapRecovery','U') IS NULL
CREATE TABLE dbo.TMapRecovery(
    UserId int NOT NULL PRIMARY KEY, CharId int NOT NULL, LoginKey int NOT NULL,
    LoginDate datetime NOT NULL, GroupId tinyint NOT NULL, ServerId tinyint NOT NULL,
    ChannelId tinyint NOT NULL, Peer varchar(48) NOT NULL, Proof binary(32) NOT NULL,
    ExpiresUtc datetime2 NULL
);
GO
CREATE OR ALTER PROCEDURE dbo.TMapProof
    @user int, @char int, @key int, @groupId tinyint, @server tinyint, @channel tinyint,
    @peer varchar(48), @proof binary(32), @consume bit
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @key=0 OR @user=0 OR @char=0 OR @peer='' RETURN 1;
    BEGIN TRANSACTION;
    DECLARE @login datetime;
    SELECT @login=dLoginDate FROM dbo.TCURRENTUSER WITH (UPDLOCK,HOLDLOCK)
    WHERE dwUserID=@user AND dwCharID=@char AND bGroupID=@groupId AND bChannel=@channel
      AND dwKEY=@key AND bLocked=CASE WHEN @consume=1 THEN 254 ELSE 0 END;
    IF @login IS NULL BEGIN ROLLBACK; RETURN 1; END;
    IF @consume=1
    BEGIN
        DELETE dbo.TMapRecovery
        WHERE UserId=@user AND CharId=@char AND LoginKey=@key AND LoginDate=@login
          AND GroupId=@groupId AND ServerId=@server AND ChannelId=@channel
          AND Peer=@peer AND Proof=@proof AND ExpiresUtc>SYSUTCDATETIME();
        IF @@ROWCOUNT<>1 BEGIN ROLLBACK; RETURN 1; END;
        UPDATE dbo.TCURRENTUSER SET bLocked=0 WHERE dwUserID=@user AND dwKEY=@key AND bLocked=254 AND dLoginDate=@login;
        IF @@ROWCOUNT<>1 BEGIN ROLLBACK; RETURN 1; END;
    END
    ELSE
    BEGIN
        DELETE dbo.TMapRecovery WHERE UserId=@user;
        INSERT dbo.TMapRecovery(UserId,CharId,LoginKey,LoginDate,GroupId,ServerId,ChannelId,Peer,Proof)
        VALUES(@user,@char,@key,@login,@groupId,@server,@channel,@peer,@proof);
    END;
    COMMIT;
    RETURN 0;
END;
GO
CREATE OR ALTER PROCEDURE dbo.TMapLeave @user int, @char int, @key int, @server tinyint, @linkLost bit
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    DECLARE @login datetime;
    SELECT @login=dLoginDate FROM dbo.TCURRENTUSER WITH (UPDLOCK,HOLDLOCK)
    WHERE dwUserID=@user AND dwKEY=@key AND @key<>0 AND bLocked=0;
    IF @linkLost=1 AND @login IS NOT NULL
    BEGIN
        UPDATE dbo.TMapRecovery SET ExpiresUtc=DATEADD(second,90,SYSUTCDATETIME())
        WHERE UserId=@user AND CharId=@char AND LoginKey=@key AND LoginDate=@login
          AND ServerId=@server AND ExpiresUtc IS NULL;
        IF @@ROWCOUNT=1
        BEGIN
            UPDATE dbo.TCURRENTUSER SET bLocked=254 WHERE dwUserID=@user AND dwKEY=@key AND dLoginDate=@login;
            COMMIT;
            RETURN;
        END;
    END;
    DELETE dbo.TMapRecovery WHERE UserId=@user AND LoginKey=@key AND LoginDate=@login;
    DELETE dbo.TCURRENTUSER WHERE dwUserID=@user AND dwKEY=@key AND dLoginDate=@login;
    COMMIT;
END;
GO
CREATE OR ALTER PROCEDURE dbo.TMapExpire
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    DELETE u FROM dbo.TCURRENTUSER u JOIN dbo.TMapRecovery r ON r.UserId=u.dwUserID AND r.LoginDate=u.dLoginDate
    WHERE u.dwKEY=r.LoginKey AND u.bLocked=254 AND r.ExpiresUtc<=SYSUTCDATETIME();
    DELETE r FROM dbo.TMapRecovery r WHERE r.ExpiresUtc<=SYSUTCDATETIME()
        OR NOT EXISTS(SELECT 1 FROM dbo.TCURRENTUSER u WHERE u.dwUserID=r.UserId AND u.dLoginDate=r.LoginDate
          AND u.dwKEY=r.LoginKey AND u.bLocked=CASE WHEN r.ExpiresUtc IS NULL THEN 0 ELSE 254 END);
    COMMIT;
END;
GO
