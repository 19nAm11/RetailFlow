using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialReferenceAndAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "retailflow");

            migrationBuilder.CreateTable(
                name: "products",
                schema: "retailflow",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sku = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_products", x => x.id);
                    table.UniqueConstraint("uq_products_sku", x => x.sku);
                    table.CheckConstraint("ck_products_name_nonblank", "name ~ '[^[:space:]]'");
                    table.CheckConstraint("ck_products_sku_canonical", "sku <> '' AND sku = upper(sku) AND sku !~ '^[[:space:]]|[[:space:]]$'");
                });

            migrationBuilder.CreateTable(
                name: "stores",
                schema: "retailflow",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    city = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    region = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    country_code = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_stores", x => x.id);
                    table.UniqueConstraint("uq_stores_code", x => x.code);
                    table.CheckConstraint("ck_stores_audit_order", "updated_at >= created_at");
                    table.CheckConstraint("ck_stores_city_nonblank", "city ~ '[^[:space:]]'");
                    table.CheckConstraint("ck_stores_code_canonical", "code ~ '^[A-Z0-9][A-Z0-9_-]*$'");
                    table.CheckConstraint("ck_stores_country_code", "country_code COLLATE \"C\" ~ '^[A-Z]{2}$'");
                    table.CheckConstraint("ck_stores_id_nonempty", "id <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("ck_stores_name_nonblank", "name ~ '[^[:space:]]'");
                    table.CheckConstraint("ck_stores_region_nonblank", "region IS NULL OR region ~ '[^[:space:]]'");
                });

            migrationBuilder.CreateTable(
                name: "users",
                schema: "retailflow",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    identity_issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    identity_subject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    is_admin = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    disabled_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_users", x => x.id);
                    table.UniqueConstraint("uq_users_identity", x => new { x.identity_issuer, x.identity_subject });
                });

            migrationBuilder.CreateTable(
                name: "access_audit",
                schema: "retailflow",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    store_id = table.Column<Guid>(type: "uuid", nullable: true),
                    action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    details = table.Column<string>(type: "jsonb", nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_access_audit", x => x.id);
                    table.ForeignKey(
                        name: "fk_access_audit_actor_user",
                        column: x => x.actor_user_id,
                        principalSchema: "retailflow",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_access_audit_store",
                        column: x => x.store_id,
                        principalSchema: "retailflow",
                        principalTable: "stores",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_access_audit_target_user",
                        column: x => x.target_user_id,
                        principalSchema: "retailflow",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "store_memberships",
                schema: "retailflow",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    store_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    granted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_store_memberships", x => new { x.user_id, x.store_id });
                    table.CheckConstraint("ck_store_memberships_revoked_at", "revoked_at IS NULL OR revoked_at >= granted_at");
                    table.CheckConstraint("ck_store_memberships_role", "role IN ('viewer', 'associate', 'manager')");
                    table.ForeignKey(
                        name: "fk_store_memberships_stores",
                        column: x => x.store_id,
                        principalSchema: "retailflow",
                        principalTable: "stores",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_store_memberships_users",
                        column: x => x.user_id,
                        principalSchema: "retailflow",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_access_audit_actor_user_id",
                schema: "retailflow",
                table: "access_audit",
                column: "actor_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_access_audit_store_id",
                schema: "retailflow",
                table: "access_audit",
                column: "store_id");

            migrationBuilder.CreateIndex(
                name: "ix_access_audit_target_history",
                schema: "retailflow",
                table: "access_audit",
                columns: new[] { "target_user_id", "occurred_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_store_memberships_active_by_store",
                schema: "retailflow",
                table: "store_memberships",
                columns: new[] { "store_id", "user_id" },
                filter: "revoked_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_store_memberships_store_id",
                schema: "retailflow",
                table: "store_memberships",
                column: "store_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "access_audit",
                schema: "retailflow");

            migrationBuilder.DropTable(
                name: "products",
                schema: "retailflow");

            migrationBuilder.DropTable(
                name: "store_memberships",
                schema: "retailflow");

            migrationBuilder.DropTable(
                name: "stores",
                schema: "retailflow");

            migrationBuilder.DropTable(
                name: "users",
                schema: "retailflow");
        }
    }
}
