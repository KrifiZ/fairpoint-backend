using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FairPoint.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class SubscriptionCustomerIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_subscriptions_stripe_customer_id",
                table: "subscriptions",
                column: "stripe_customer_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_subscriptions_stripe_customer_id",
                table: "subscriptions");
        }
    }
}
