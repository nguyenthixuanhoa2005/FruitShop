-- Migration Chương 5: Phòng chống LFI và LFD (Bảng lưu metadata tệp đặc thù theo ID/GUID)
-- Chạy an toàn nhiều lần (idempotent) trên SQL Server database fruit_shop

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('dbo.user_files', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.user_files (
        id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
        owner_id INT NOT NULL,
        order_id INT NULL,
        category NVARCHAR(50) NOT NULL CONSTRAINT DF_user_files_category DEFAULT N'Document',
        original_name NVARCHAR(255) NOT NULL,
        stored_name NVARCHAR(255) NOT NULL,
        content_type NVARCHAR(100) NOT NULL,
        file_size BIGINT NOT NULL,
        cloud_public_id NVARCHAR(500) NULL,
        cloud_resource_type NVARCHAR(30) NULL,
        is_cloud_synced BIT NOT NULL CONSTRAINT DF_user_files_cloud_synced DEFAULT 0,
        created_at DATETIME2 NOT NULL CONSTRAINT DF_user_files_created_at DEFAULT GETUTCDATE(),
        CONSTRAINT FK_user_files_users FOREIGN KEY (owner_id) REFERENCES dbo.users(id) ON DELETE CASCADE,
        CONSTRAINT FK_user_files_orders FOREIGN KEY (order_id) REFERENCES dbo.orders(id) ON DELETE NO ACTION
    );

    CREATE INDEX idx_user_files_owner_created ON dbo.user_files(owner_id, created_at DESC);
    CREATE INDEX idx_user_files_order ON dbo.user_files(order_id);
END
GO
