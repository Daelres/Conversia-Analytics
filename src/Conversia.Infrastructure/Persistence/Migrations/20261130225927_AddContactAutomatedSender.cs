using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Conversia.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddContactAutomatedSender : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AutomatedSender",
                table: "Contacts",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "None");

            migrationBuilder.AddColumn<DateTime>(
                name: "AutomatedSenderAt",
                table: "Contacts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutomatedSenderReason",
                table: "Contacts",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "AutomatedSenderPhrases",
                table: "AssistantSettings",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutomatedSender",
                table: "Contacts");

            migrationBuilder.DropColumn(
                name: "AutomatedSenderAt",
                table: "Contacts");

            migrationBuilder.DropColumn(
                name: "AutomatedSenderReason",
                table: "Contacts");

            migrationBuilder.DropColumn(
                name: "AutomatedSenderPhrases",
                table: "AssistantSettings");
        }
    }
}
