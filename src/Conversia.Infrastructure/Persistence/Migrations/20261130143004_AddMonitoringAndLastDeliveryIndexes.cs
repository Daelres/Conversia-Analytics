using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Conversia.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMonitoringAndLastDeliveryIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Indexes only, no data change. Built CONCURRENTLY on existing, possibly large tables (the same pattern as
            // AddMediaStorageAndCoexistence), so webhooks and messages keep being written meanwhile; a previous attempt that failed half way
            // leaves an INVALID index, dropped first.

            // The last delivery of each line (the messages summary): a backward step per line instead of every delivery of the company.
            migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS \"IX_WebhookEvents_ChannelId_TenantId_ReceivedAt\";", suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_WebhookEvents_ChannelId_TenantId_ReceivedAt\" ON \"WebhookEvents\" (\"ChannelId\", \"TenantId\", \"ReceivedAt\" DESC);",
                suppressTransaction: true);

            // The monitoring's failed downloads of the last 24 hours, platform-wide and for one company: only the failed rows are indexed.
            migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS \"IX_Messages_MediaFailed\";", suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_Messages_MediaFailed\" ON \"Messages\" (\"UpdatedAt\", \"TenantId\") WHERE \"MediaStatus\" = 'Failed';",
                suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS \"IX_WebhookEvents_ChannelId_TenantId_ReceivedAt\";", suppressTransaction: true);
            migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS \"IX_Messages_MediaFailed\";", suppressTransaction: true);
        }
    }
}
