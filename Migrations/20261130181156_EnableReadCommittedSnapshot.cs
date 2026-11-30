using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClinicSaaS.API.Migrations
{
    /// <inheritdoc />
    public partial class EnableReadCommittedSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ALTER DATABASE لا يعمل داخل معاملة، ولا يُطبَّق أصلاً على SQLite
            // (النسخة المحلية تستخدم EnsureCreated لا Migrate، فهذه العبارة لن تُنفَّذ هناك).
            migrationBuilder.Sql(@"
IF EXISTS (SELECT 1 FROM sys.databases WHERE name = DB_NAME() AND is_read_committed_snapshot_on = 0)
BEGIN
    DECLARE @sql nvarchar(500) = N'ALTER DATABASE [' + DB_NAME() + N'] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE';
    EXEC sp_executesql @sql;
END
", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
IF EXISTS (SELECT 1 FROM sys.databases WHERE name = DB_NAME() AND is_read_committed_snapshot_on = 1)
BEGIN
    DECLARE @sql nvarchar(500) = N'ALTER DATABASE [' + DB_NAME() + N'] SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE';
    EXEC sp_executesql @sql;
END
", suppressTransaction: true);
        }
    }
}
