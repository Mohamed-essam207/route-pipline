-- Routes tables for SQL Server.
-- Run once on the app database. Safe to re-run (every CREATE checks first).
-- Lines are never deleted: a line removed from the Excel file is marked IsActive = 0,
-- so bookings, favourites or history that point to LineId keep working.

IF OBJECT_ID('dbo.RouteLines') IS NULL
CREATE TABLE dbo.RouteLines (
    LineId         NVARCHAR(100) NOT NULL CONSTRAINT PK_RouteLines PRIMARY KEY,   -- stable id, e.g. M950-3a509f or Z1
    LineNumber     NVARCHAR(50)  NOT NULL,                                        -- number shown to passengers, e.g. 24 ط
    OldNumber      NVARCHAR(50)  NULL,
    VehicleTypeAr  NVARCHAR(50)  NOT NULL,
    VehicleTypeEn  NVARCHAR(50)  NOT NULL,
    CityAr         NVARCHAR(200) NOT NULL,
    CityEn         NVARCHAR(200) NOT NULL,
    StopsStatus    NVARCHAR(30)  NOT NULL,                                        -- verified | auto_split | draft_split | terminals_only
    FromAr         NVARCHAR(300) NOT NULL,
    FromEn         NVARCHAR(300) NOT NULL,
    ToAr           NVARCHAR(300) NOT NULL,
    ToEn           NVARCHAR(300) NOT NULL,
    IsActive       BIT           NOT NULL CONSTRAINT DF_RouteLines_IsActive DEFAULT 1,
    UpdatedAt      DATETIME2     NOT NULL CONSTRAINT DF_RouteLines_UpdatedAt DEFAULT SYSUTCDATETIME()
);

IF OBJECT_ID('dbo.RouteLineStops') IS NULL
CREATE TABLE dbo.RouteLineStops (
    LineId     NVARCHAR(100) NOT NULL,
    StopOrder  INT           NOT NULL,
    NameAr     NVARCHAR(300) NOT NULL,
    NameEn     NVARCHAR(300) NOT NULL,
    CONSTRAINT PK_RouteLineStops PRIMARY KEY (LineId, StopOrder),
    CONSTRAINT FK_RouteLineStops_Line FOREIGN KEY (LineId) REFERENCES dbo.RouteLines (LineId) ON DELETE CASCADE
);

-- Helps the passenger search: "which lines pass through this stop?"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RouteLineStops_NameAr')
CREATE INDEX IX_RouteLineStops_NameAr ON dbo.RouteLineStops (NameAr) INCLUDE (LineId, StopOrder);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RouteLineStops_NameEn')
CREATE INDEX IX_RouteLineStops_NameEn ON dbo.RouteLineStops (NameEn) INCLUDE (LineId, StopOrder);

-- One row: the app compares this version with its own copy to know whether to reload.
IF OBJECT_ID('dbo.RoutesVersion') IS NULL
CREATE TABLE dbo.RoutesVersion (
    Id           INT           NOT NULL CONSTRAINT PK_RoutesVersion PRIMARY KEY CONSTRAINT CK_RoutesVersion_One CHECK (Id = 1),
    Version      NVARCHAR(20)  NOT NULL,
    LineCount    INT           NOT NULL,
    PublishedAt  DATETIME2     NOT NULL
);

-- History of every publish: who, when, what changed, and the full report.
IF OBJECT_ID('dbo.RoutesPublishLog') IS NULL
CREATE TABLE dbo.RoutesPublishLog (
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_RoutesPublishLog PRIMARY KEY,
    Version      NVARCHAR(20)  NOT NULL,
    LineCount    INT           NOT NULL,
    AddedCount   INT           NOT NULL,
    RemovedCount INT           NOT NULL,
    EditedCount  INT           NOT NULL,
    ReportMd     NVARCHAR(MAX) NOT NULL,
    PublishedBy  NVARCHAR(200) NULL,
    PublishedAt  DATETIME2     NOT NULL CONSTRAINT DF_RoutesPublishLog_At DEFAULT SYSUTCDATETIME()
);
