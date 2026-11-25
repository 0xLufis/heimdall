using System;
using System.Collections.Generic;
using System.Text.Json;
using Heimdall.Shared.Data.DatabaseObjects;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Heimdall.Shared.Migrations
{
    /// <summary>
    /// The baseline: the whole schema as the 52 migrations up to <c>20261118194559_AuditLogImmutability</c> left it,
    /// squashed into one migration. The generated part comes from the model; the hand-written database objects at the
    /// end of <see cref="Up"/> (and the start of <see cref="Down"/>) are not in the model and live in
    /// <see cref="Heimdall.Shared.Data.DatabaseObjects"/>. A database that already has the old chain applied is moved onto
    /// this baseline with <c>infra/database/baseline-existing-database.sql</c> instead of running it.
    /// The auth.* tables are not here: Drizzle owns them (<c>ExcludeFromMigrations</c>).
    /// </summary>
    public partial class InitialSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "backend");

            migrationBuilder.CreateTable(
                name: "ad_ou_governances",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ou_path = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    access_level = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    is_approved = table.Column<bool>(type: "boolean", nullable: false),
                    approved_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    notes = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ad_ou_governances", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "alert_events",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    rule_id = table.Column<Guid>(type: "uuid", nullable: false),
                    rule_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    condition_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    severity = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    observed_value = table.Column<double>(type: "double precision", nullable: true),
                    threshold = table.Column<double>(type: "double precision", nullable: true),
                    triggered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    acknowledged_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    acknowledged_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alert_events", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "alert_rules",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    condition_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: true),
                    metric = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    comparison = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    threshold = table.Column<double>(type: "double precision", nullable: true),
                    stale_after_seconds = table.Column<int>(type: "integer", nullable: true),
                    open_ticket_threshold = table.Column<int>(type: "integer", nullable: true),
                    ticket_priority = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    severity = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    cooldown_seconds = table.Column<int>(type: "integer", nullable: false),
                    created_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alert_rules", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "audit_logs",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    user_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    entity_type = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    entity_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    old_values_json = table.Column<string>(type: "text", nullable: true),
                    new_values_json = table.Column<string>(type: "text", nullable: true),
                    ip_address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    timestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_logs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "automation_api_keys",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    system_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    key_prefix = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    key_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    scopes = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    created_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_automation_api_keys", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "client_certificates",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: true),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    common_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    thumbprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    valid_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    revocation_reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ad_ou_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    profile_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    is_root_ca = table.Column<bool>(type: "boolean", nullable: false),
                    raw_pem = table.Column<string>(type: "text", nullable: true),
                    issuer = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    key_algorithm = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    serial_number = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    private_key_pem = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_client_certificates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "client_pc_metric_minutes",
                schema: "backend",
                columns: table => new
                {
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: false),
                    bucket_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    sample_count = table.Column<int>(type: "integer", nullable: false),
                    cpu_sum = table.Column<double>(type: "double precision", nullable: false),
                    cpu_count = table.Column<int>(type: "integer", nullable: false),
                    memory_sum = table.Column<double>(type: "double precision", nullable: false),
                    memory_count = table.Column<int>(type: "integer", nullable: false),
                    disk_free_bytes_sum = table.Column<double>(type: "double precision", nullable: false),
                    disk_free_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_client_pc_metric_minutes", x => new { x.client_pc_id, x.bucket_start });
                });

            migrationBuilder.CreateTable(
                name: "client_pcs",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    mac_address = table.Column<string>(type: "character varying(17)", maxLength: 17, nullable: false),
                    ip_address = table.Column<string>(type: "text", nullable: true),
                    machine_identifier = table.Column<string>(type: "text", nullable: true),
                    hostname = table.Column<string>(type: "text", nullable: true),
                    last_online = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    pinned_object_handle = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    free_disk_space = table.Column<DiskSpaceInfo>(type: "jsonb", nullable: true),
                    system_metadata = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                    monitoring_config = table.Column<ResourceMonitoringConfig>(type: "jsonb", nullable: true),
                    resource_averages = table.Column<ResourceAverages>(type: "jsonb", nullable: true),
                    alerting_limits = table.Column<AlertingLimits>(type: "jsonb", nullable: true),
                    vlan_id = table.Column<int>(type: "integer", nullable: true),
                    vlan_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    subnet = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ad_ou_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ou_tags = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                    certificate_thumbprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    certificate_profile_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_client_pcs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "component_recipes",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    recipe_code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    category = table.Column<string>(type: "text", nullable: false),
                    extends_recipe_id = table.Column<Guid>(type: "uuid", nullable: true),
                    manufacturer = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    model_number = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    base_cost_eur = table.Column<decimal>(type: "numeric", nullable: true),
                    specification_schema_json = table.Column<string>(type: "text", nullable: true),
                    auto_tags = table.Column<List<string>>(type: "text[]", nullable: false),
                    eplan_cad_defaults_json = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_component_recipes", x => x.id);
                    table.ForeignKey(
                        name: "fk_component_recipes_component_recipes_extends_recipe_id",
                        column: x => x.extends_recipe_id,
                        principalSchema: "backend",
                        principalTable: "component_recipes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "error_catalog_revisions",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_key = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    changed_definitions = table.Column<int>(type: "integer", nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_error_catalog_revisions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "escalation_matrix_versions",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    definition_json = table.Column<string>(type: "jsonb", nullable: false),
                    change_note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    restored_from_version = table.Column<int>(type: "integer", nullable: true),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_escalation_matrix_versions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "escalation_runner_leases",
                schema: "backend",
                columns: table => new
                {
                    name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    lease_owner = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_escalations = table.Column<int>(type: "integer", nullable: false),
                    last_run_closures = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_escalation_runner_leases", x => x.name);
                });

            migrationBuilder.CreateTable(
                name: "floor_plan_anchor",
                schema: "backend",
                columns: table => new
                {
                    handle = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    x = table.Column<double>(type: "double precision", nullable: true),
                    y = table.Column<double>(type: "double precision", nullable: true)
                },
                constraints: table =>
                {
                });

            migrationBuilder.CreateTable(
                name: "floor_plans",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    svg_content = table.Column<string>(type: "text", nullable: false),
                    anchors = table.Column<List<FloorPlanAnchor>>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_floor_plans", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "functional_settings",
                schema: "backend",
                columns: table => new
                {
                    key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    value_json = table.Column<string>(type: "text", nullable: false),
                    category = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    updated_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_functional_settings", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "generic_templates",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    template_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    category = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    extends_template_id = table.Column<Guid>(type: "uuid", nullable: true),
                    tags = table.Column<List<string>>(type: "text[]", nullable: false),
                    schema_json = table.Column<string>(type: "text", nullable: false),
                    default_values_json = table.Column<string>(type: "text", nullable: false),
                    ui_config_json = table.Column<string>(type: "text", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    is_builtin = table.Column<bool>(type: "boolean", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_generic_templates", x => x.id);
                    table.ForeignKey(
                        name: "fk_generic_templates_generic_templates_extends_template_id",
                        column: x => x.extends_template_id,
                        principalSchema: "backend",
                        principalTable: "generic_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "inventory_asset_templates",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    top_level_category = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    extends_template_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    identifier_pattern = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    sequential_counter = table.Column<int>(type: "integer", nullable: false),
                    description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    fixed_fields_json = table.Column<string>(type: "jsonb", nullable: false),
                    instance_fields_schema_json = table.Column<string>(type: "jsonb", nullable: false),
                    tags = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_asset_templates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "inventory_spare_part_policies",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    machine_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    machine_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    part_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    part_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    custom_identifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    units_per_machine = table.Column<int>(type: "integer", nullable: false),
                    fractional_ratio = table.Column<double>(type: "double precision", nullable: false),
                    min_quantity = table.Column<double>(type: "double precision", nullable: true),
                    min_quantity_scalar = table.Column<double>(type: "double precision", nullable: true),
                    upper_bound_quantity = table.Column<int>(type: "integer", nullable: true),
                    upper_bound_cost_eur = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    active_machines_in_production = table.Column<int>(type: "integer", nullable: false),
                    unit_price_eur = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    alternate_part_ids = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_spare_part_policies", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "inventory_suppliers",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    website = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    contact_person = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    email = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    phone_number = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    lead_time_days = table.Column<int>(type: "integer", nullable: true),
                    address = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_suppliers", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "inventory_usage_records",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    inventory_item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    quantity_delta = table.Column<int>(type: "integer", nullable: false),
                    quantity_after = table.Column<int>(type: "integer", nullable: true),
                    serialized_item_id = table.Column<Guid>(type: "uuid", nullable: true),
                    condition = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    production_line = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    project = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    department = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    technician = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: true),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: true),
                    notes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    performed_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    performed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_usage_records", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "known_tags",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    value = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    category = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    usage_count = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_known_tags", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "lua_scripts",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    trigger_type = table.Column<int>(type: "integer", nullable: false),
                    code = table.Column<string>(type: "text", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_executed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_execution_success = table.Column<bool>(type: "boolean", nullable: true),
                    last_execution_error = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    metadata_json = table.Column<string>(type: "text", nullable: true),
                    run_as_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    run_as_user_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lua_scripts", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "machine_groups",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    parent_id = table.Column<Guid>(type: "uuid", nullable: true),
                    color = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    lead_engineer_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    lead_engineer_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    machine_ids_json = table.Column<string>(type: "text", nullable: false),
                    machine_types_json = table.Column<string>(type: "text", nullable: true),
                    group_type = table.Column<string>(type: "text", nullable: false),
                    interface_contract = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    technology_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_machine_groups", x => x.id);
                    table.ForeignKey(
                        name: "fk_machine_groups_machine_groups_parent_id",
                        column: x => x.parent_id,
                        principalSchema: "backend",
                        principalTable: "machine_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "malformed_telemetry_quarantine",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_identifier = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ingestion_channel = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    error_reason = table.Column<string>(type: "text", nullable: false),
                    raw_payload = table.Column<string>(type: "text", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    quarantined_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_malformed_telemetry_quarantine", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "manufacturers",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    website = table.Column<string>(type: "text", nullable: true),
                    support_contact = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_manufacturers", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "organization_settings",
                schema: "backend",
                columns: table => new
                {
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    time_zone = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, defaultValue: "UTC"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_organization_settings", x => x.organization_id);
                });

            migrationBuilder.CreateTable(
                name: "ou_certificate_rules",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ou_path = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    profile_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    validity_years = table.Column<int>(type: "integer", nullable: false),
                    auto_enroll = table.Column<bool>(type: "boolean", nullable: false),
                    key_algorithm = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ou_certificate_rules", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "personnel_groups",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    discipline = table.Column<string>(type: "text", nullable: false),
                    shift_pattern = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_personnel_groups", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "plugin_packages",
                schema: "backend",
                columns: table => new
                {
                    plugin_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    manifest_json = table.Column<string>(type: "text", nullable: false),
                    bundle_json = table.Column<string>(type: "text", nullable: false),
                    bundle_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    is_double_signed = table.Column<bool>(type: "boolean", nullable: false),
                    registered_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_plugin_packages", x => x.plugin_id);
                });

            migrationBuilder.CreateTable(
                name: "responsible_teams",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_responsible_teams", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "schema_version_manifest",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    schema_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    migration_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    applied_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_schema_version_manifest", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "security_group_mappings",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    identity_provider = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    group_identifier = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    display_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    mapped_role = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    organization_id = table.Column<string>(type: "text", nullable: true),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    source_ticket_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    source_system = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    requested_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    approved_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_security_group_mappings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "security_groups",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    parent_group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    permissions_json = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_security_groups", x => x.id);
                    table.ForeignKey(
                        name: "fk_security_groups_security_groups_parent_group_id",
                        column: x => x.parent_group_id,
                        principalSchema: "backend",
                        principalTable: "security_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "shift_absences",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    technician_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    technician_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    start_date = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    end_date = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    marked_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    backup_technician_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    backup_technician_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shift_absences", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "skill_definitions",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    category = table.Column<string>(type: "text", nullable: false),
                    issuer = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    validity_months = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_skill_definitions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "station_telemetry_minutes",
                schema: "backend",
                columns: table => new
                {
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    metric = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    bucket_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    sample_count = table.Column<int>(type: "integer", nullable: false),
                    sum = table.Column<double>(type: "double precision", nullable: false),
                    min = table.Column<double>(type: "double precision", nullable: false),
                    max = table.Column<double>(type: "double precision", nullable: false),
                    last = table.Column<double>(type: "double precision", nullable: false),
                    last_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_station_telemetry_minutes", x => new { x.machine_id, x.metric, x.bucket_start });
                });

            migrationBuilder.CreateTable(
                name: "stored_files",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    content_type = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    content = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_stored_files", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "suppliers",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    website = table.Column<string>(type: "text", nullable: true),
                    contact_person = table.Column<string>(type: "text", nullable: true),
                    email = table.Column<string>(type: "text", nullable: true),
                    phone_number = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    lead_time_days = table.Column<int>(type: "integer", nullable: false),
                    address = table.Column<string>(type: "text", nullable: true),
                    notes = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_suppliers", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "system_settings",
                schema: "backend",
                columns: table => new
                {
                    key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    value_json = table.Column<string>(type: "text", nullable: false),
                    category = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    updated_by = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_system_settings", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "task_board_tasks",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    task_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    priority = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "Medium"),
                    severity = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "Moderate"),
                    assignee = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sort_order = table.Column<double>(type: "double precision", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_task_board_tasks", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "task_tracker_connections",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    base_url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    deployment = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    username = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    api_token = table.Column<string>(type: "text", nullable: true),
                    webhook_secret = table.Column<string>(type: "text", nullable: true),
                    default_project_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    default_issue_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    settings_json = table.Column<string>(type: "text", nullable: true),
                    auto_close_tickets = table.Column<bool>(type: "boolean", nullable: false),
                    poll_interval_seconds = table.Column<int>(type: "integer", nullable: false),
                    webhooks_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    last_polled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_poll_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    last_webhook_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_task_tracker_connections", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "technician_rules",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    technician_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    technician_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    technician_email = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    scope_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    target_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    category_filter = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    backup_technician_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    backup_technician_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    assigned_by_role = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_technician_rules", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ticket_error_template_versions",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    template_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false),
                    catalog_revision = table.Column<int>(type: "integer", nullable: false),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    numeric_code = table.Column<int>(type: "integer", nullable: true),
                    category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    error_group = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    short_description = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    content_json = table.Column<string>(type: "jsonb", nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    change_kind = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    is_retired = table.Column<bool>(type: "boolean", nullable: false),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_error_template_versions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ticket_error_templates",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    error_group = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    numeric_code = table.Column<int>(type: "integer", nullable: true),
                    current_version = table.Column<int>(type: "integer", nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    short_description = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    detailed_description = table.Column<string>(type: "text", nullable: false),
                    target_kanban_state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    external_escalation_target = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    default_tags = table.Column<string>(type: "jsonb", nullable: false),
                    sample_telemetry_keys = table.Column<string>(type: "jsonb", nullable: false),
                    affected_machine_types = table.Column<string>(type: "jsonb", nullable: false),
                    assigned_technologies = table.Column<string>(type: "jsonb", nullable: false),
                    assigned_machine_groups = table.Column<string>(type: "jsonb", nullable: false),
                    assigned_machine_ids = table.Column<string>(type: "jsonb", nullable: false),
                    sample_fb_state_json = table.Column<string>(type: "jsonb", nullable: true),
                    updated_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_error_templates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ticket_number_counters",
                schema: "backend",
                columns: table => new
                {
                    organization_key = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    last_number = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_number_counters", x => x.organization_key);
                });

            migrationBuilder.CreateTable(
                name: "trusted_ca_certificates",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    issuer = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    thumbprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    serial_number = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    is_self_signed = table.Column<bool>(type: "boolean", nullable: false),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    valid_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    raw_pem = table.Column<string>(type: "text", nullable: true),
                    csr_pem = table.Column<string>(type: "text", nullable: true),
                    private_key_pem = table.Column<string>(type: "text", nullable: true),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    notes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_trusted_ca_certificates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "user_roles",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    privileges = table.Column<JsonDocument>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_roles", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "agent_crash_reports",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: true),
                    machine_identifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    hostname = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    crashed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    received_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    exit_code = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    exception_type = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    stack_trace = table.Column<string>(type: "text", nullable: true),
                    working_set_bytes = table.Column<long>(type: "bigint", nullable: false),
                    thread_count = table.Column<int>(type: "integer", nullable: false),
                    environment_info = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_crash_reports", x => x.id);
                    table.ForeignKey(
                        name: "fk_agent_crash_reports_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "agent_events",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    message = table.Column<string>(type: "text", nullable: false),
                    level = table.Column<string>(type: "text", nullable: false),
                    timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    event_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    phase = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    session_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    payload_json = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_agent_events_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "diagnostic_snapshots",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: false),
                    hostname = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    machine_identifier = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    captured_by_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    captured_by_user_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    captured_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    snapshot_payload_json = table.Column<string>(type: "text", nullable: false),
                    payload_hash_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_diagnostic_snapshots", x => x.id);
                    table.ForeignKey(
                        name: "fk_diagnostic_snapshots_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "queued_agent_commands",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    type = table.Column<string>(type: "text", nullable: false),
                    payload = table.Column<string>(type: "text", nullable: false),
                    signature = table.Column<string>(type: "text", nullable: true),
                    envelope_signature = table.Column<string>(type: "text", nullable: true),
                    nonce = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    target_machine_identifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    is_processed = table.Column<bool>(type: "boolean", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    delivered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    result = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_queued_agent_commands", x => x.id);
                    table.ForeignKey(
                        name: "fk_queued_agent_commands_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "inventory_item_tags",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tag_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tag_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    tag_value = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_item_tags", x => x.id);
                    table.ForeignKey(
                        name: "fk_inventory_item_tags_known_tags_tag_id",
                        column: x => x.tag_id,
                        principalSchema: "backend",
                        principalTable: "known_tags",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "lua_access_requests",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    script_id = table.Column<Guid>(type: "uuid", nullable: false),
                    script_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    right = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    source_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    requested_by_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    requested_by_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_by_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    decided_by_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decision_note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closed_by_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    closed_by_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closed_note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lua_access_requests", x => x.id);
                    table.ForeignKey(
                        name: "fk_lua_access_requests_lua_scripts_script_id",
                        column: x => x.script_id,
                        principalSchema: "backend",
                        principalTable: "lua_scripts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "lua_script_runs",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    script_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    trigger = table.Column<int>(type: "integer", nullable: false),
                    scheduled_for = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<int>(type: "integer", nullable: false),
                    duration_ms = table.Column<long>(type: "bigint", nullable: false),
                    output = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                    error = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    writes_applied = table.Column<int>(type: "integer", nullable: false),
                    instance_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    triggered_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    run_as = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lua_script_runs", x => x.id);
                    table.ForeignKey(
                        name: "fk_lua_script_runs_lua_scripts_script_id",
                        column: x => x.script_id,
                        principalSchema: "backend",
                        principalTable: "lua_scripts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "lua_script_schedules",
                schema: "backend",
                columns: table => new
                {
                    script_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    kind = table.Column<int>(type: "integer", nullable: false),
                    cron_expression = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    interval_seconds = table.Column<int>(type: "integer", nullable: true),
                    time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    missed_run_policy = table.Column<int>(type: "integer", nullable: false),
                    timeout_seconds = table.Column<int>(type: "integer", nullable: false),
                    target_station_ids_json = table.Column<string>(type: "text", nullable: true),
                    target_machine_group_ids_json = table.Column<string>(type: "text", nullable: true),
                    run_as_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    run_as_user_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    next_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_status = table.Column<int>(type: "integer", nullable: true),
                    lease_owner = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    version = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lua_script_schedules", x => x.script_id);
                    table.ForeignKey(
                        name: "fk_lua_script_schedules_lua_scripts_script_id",
                        column: x => x.script_id,
                        principalSchema: "backend",
                        principalTable: "lua_scripts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "delegation_recipes",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    discipline = table.Column<string>(type: "text", nullable: false),
                    trigger_event_category = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    allowed_schedules = table.Column<int>(type: "integer", nullable: false),
                    required_skill_ids_json = table.Column<string>(type: "text", nullable: false),
                    required_skill_codes_json = table.Column<string>(type: "text", nullable: false),
                    primary_personnel_group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    primary_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    primary_user_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    on_call_fallback_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    on_call_fallback_user_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    escalation_group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    escalation_timeout_minutes = table.Column<int>(type: "integer", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    technology = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    is_technology_primary = table.Column<bool>(type: "boolean", nullable: false),
                    is_complete_machine_dedication = table.Column<bool>(type: "boolean", nullable: false),
                    maintenance_group_ids_json = table.Column<string>(type: "text", nullable: false),
                    machine_group_ids_json = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_delegation_recipes", x => x.id);
                    table.ForeignKey(
                        name: "fk_delegation_recipes_personnel_groups_escalation_group_id",
                        column: x => x.escalation_group_id,
                        principalSchema: "backend",
                        principalTable: "personnel_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_delegation_recipes_personnel_groups_primary_personnel_group",
                        column: x => x.primary_personnel_group_id,
                        principalSchema: "backend",
                        principalTable: "personnel_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "personnel_group_members",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    personnel_group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    user_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    joined_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_personnel_group_members", x => x.id);
                    table.ForeignKey(
                        name: "fk_personnel_group_members_personnel_groups_personnel_group_id",
                        column: x => x.personnel_group_id,
                        principalSchema: "backend",
                        principalTable: "personnel_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PcResponsibilities",
                schema: "backend",
                columns: table => new
                {
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: false),
                    responsible_teams_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_pc_responsibilities", x => new { x.client_pc_id, x.responsible_teams_id });
                    table.ForeignKey(
                        name: "fk_pc_responsibilities_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_pc_responsibilities_responsible_teams_responsible_teams_id",
                        column: x => x.responsible_teams_id,
                        principalSchema: "backend",
                        principalTable: "responsible_teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "security_group_members",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    security_group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    assigned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_security_group_members", x => x.id);
                    table.ForeignKey(
                        name: "fk_security_group_members_security_groups_security_group_id",
                        column: x => x.security_group_id,
                        principalSchema: "backend",
                        principalTable: "security_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "personnel_skills",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    skill_id = table.Column<Guid>(type: "uuid", nullable: false),
                    certified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    certificate_number = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    verified_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_personnel_skills", x => x.id);
                    table.ForeignKey(
                        name: "fk_personnel_skills_skill_definitions_skill_id",
                        column: x => x.skill_id,
                        principalSchema: "backend",
                        principalTable: "skill_definitions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "delegation_machine_groups",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    delegation_recipe_id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    assigned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_delegation_machine_groups", x => x.id);
                    table.ForeignKey(
                        name: "fk_delegation_machine_groups_delegation_recipes_delegation_rec",
                        column: x => x.delegation_recipe_id,
                        principalSchema: "backend",
                        principalTable: "delegation_recipes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_delegation_machine_groups_machine_groups_machine_group_id",
                        column: x => x.machine_group_id,
                        principalSchema: "backend",
                        principalTable: "machine_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "delegation_maintenance_groups",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    delegation_recipe_id = table.Column<Guid>(type: "uuid", nullable: false),
                    maintenance_group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    assigned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_delegation_maintenance_groups", x => x.id);
                    table.ForeignKey(
                        name: "fk_delegation_maintenance_groups_delegation_recipes_delegation",
                        column: x => x.delegation_recipe_id,
                        principalSchema: "backend",
                        principalTable: "delegation_recipes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_delegation_maintenance_groups_personnel_groups_maintenance_",
                        column: x => x.maintenance_group_id,
                        principalSchema: "backend",
                        principalTable: "personnel_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "component_part_histories",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    component_id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    swapped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    swapped_by_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    swapped_by_user_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    previous_part_id = table.Column<Guid>(type: "uuid", nullable: true),
                    previous_part_serial_number = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    new_part_id = table.Column<Guid>(type: "uuid", nullable: true),
                    new_part_serial_number = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    reason = table.Column<string>(type: "text", nullable: false),
                    previous_part_disposition = table.Column<string>(type: "text", nullable: false),
                    associated_ticket_id = table.Column<Guid>(type: "uuid", nullable: true),
                    notes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    previous_state_snapshot_json = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_component_part_histories", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "component_telemetry_bindings",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    component_id = table.Column<Guid>(type: "uuid", nullable: false),
                    metric = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    label = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_component_telemetry_bindings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "equipment_interconnects",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_equipment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_equipment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    interconnect_type = table.Column<string>(type: "text", nullable: false),
                    connection_string = table.Column<string>(type: "text", nullable: true),
                    port_or_address = table.Column<string>(type: "text", nullable: true),
                    protocol = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: true),
                    metadata = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_equipment_interconnects", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "hardware_assets",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<string>(type: "text", nullable: true),
                    model_number = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_hardware_assets", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "inventory_items",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<string>(type: "text", nullable: true),
                    cost_in_huf = table.Column<decimal>(type: "numeric", nullable: true),
                    purchase_date = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    serial_number = table.Column<string>(type: "text", nullable: true),
                    manufacturer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    supplier_id = table.Column<Guid>(type: "uuid", nullable: true),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: true),
                    parent_id = table.Column<Guid>(type: "uuid", nullable: true),
                    metadata = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                    storage_location = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    equipment_status = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: true),
                    stock_quantity = table.Column<int>(type: "integer", nullable: true),
                    min_stock_threshold = table.Column<int>(type: "integer", nullable: true),
                    is_stock_item = table.Column<bool>(type: "boolean", nullable: false),
                    technology = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    condition = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    external_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    template_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_inventory_items", x => x.id);
                    table.ForeignKey(
                        name: "fk_inventory_items_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_inventory_items_inventory_asset_templates_template_id",
                        column: x => x.template_id,
                        principalSchema: "backend",
                        principalTable: "inventory_asset_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_inventory_items_inventory_items_parent_id",
                        column: x => x.parent_id,
                        principalSchema: "backend",
                        principalTable: "inventory_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_inventory_items_manufacturers_manufacturer_id",
                        column: x => x.manufacturer_id,
                        principalSchema: "backend",
                        principalTable: "manufacturers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_inventory_items_suppliers_supplier_id",
                        column: x => x.supplier_id,
                        principalSchema: "backend",
                        principalTable: "suppliers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ItemResponsibilities",
                schema: "backend",
                columns: table => new
                {
                    managed_items_id = table.Column<Guid>(type: "uuid", nullable: false),
                    responsible_teams_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_item_responsibilities", x => new { x.managed_items_id, x.responsible_teams_id });
                    table.ForeignKey(
                        name: "fk_item_responsibilities_inventory_items_managed_items_id",
                        column: x => x.managed_items_id,
                        principalSchema: "backend",
                        principalTable: "inventory_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_item_responsibilities_responsible_teams_responsible_teams_id",
                        column: x => x.responsible_teams_id,
                        principalSchema: "backend",
                        principalTable: "responsible_teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "pc_hardware",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    capacity = table.Column<string>(type: "text", nullable: true),
                    type = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pc_hardware", x => x.id);
                    table.ForeignKey(
                        name: "fk_pc_hardware_inventory_items_id",
                        column: x => x.id,
                        principalSchema: "backend",
                        principalTable: "inventory_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "software_assets",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    software_type = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<string>(type: "text", nullable: true),
                    author = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    checksum_sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    license_key = table.Column<string>(type: "text", nullable: true),
                    specific_data_json = table.Column<string>(type: "text", nullable: true),
                    hardware_component_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_software_assets", x => x.id);
                    table.ForeignKey(
                        name: "fk_software_assets_hardware_assets_hardware_component_id",
                        column: x => x.hardware_component_id,
                        principalSchema: "backend",
                        principalTable: "hardware_assets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_software_assets_inventory_items_id",
                        column: x => x.id,
                        principalSchema: "backend",
                        principalTable: "inventory_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "stations",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    custom_identifier = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    machine_type = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    decommission_reason = table.Column<string>(type: "text", nullable: true),
                    decommission_date = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decommission_disposition = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    technologies = table.Column<List<string>>(type: "text[]", nullable: true),
                    spoc = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    spoc_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    owner = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    owner_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    group_id = table.Column<string>(type: "text", nullable: true),
                    sub_line_group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    line_group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    business_unit_group_id = table.Column<Guid>(type: "uuid", nullable: true),
                    parent_machine_id = table.Column<Guid>(type: "uuid", nullable: true),
                    sub_machine_index = table.Column<int>(type: "integer", nullable: true),
                    cell_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    pinned_object_handle = table.Column<string>(type: "text", nullable: true),
                    preferred_technician_id = table.Column<string>(type: "text", nullable: true),
                    preferred_technician_name = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_stations", x => x.id);
                    table.ForeignKey(
                        name: "fk_stations_inventory_items_id",
                        column: x => x.id,
                        principalSchema: "backend",
                        principalTable: "inventory_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_stations_machine_groups_business_unit_group_id",
                        column: x => x.business_unit_group_id,
                        principalSchema: "backend",
                        principalTable: "machine_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_stations_machine_groups_line_group_id",
                        column: x => x.line_group_id,
                        principalSchema: "backend",
                        principalTable: "machine_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_stations_machine_groups_project_group_id",
                        column: x => x.project_group_id,
                        principalSchema: "backend",
                        principalTable: "machine_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_stations_machine_groups_sub_line_group_id",
                        column: x => x.sub_line_group_id,
                        principalSchema: "backend",
                        principalTable: "machine_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_stations_stations_parent_machine_id",
                        column: x => x.parent_machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "software_components",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_software_components", x => x.id);
                    table.ForeignKey(
                        name: "fk_software_components_software_assets_id",
                        column: x => x.id,
                        principalSchema: "backend",
                        principalTable: "software_assets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "license_assets",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    license_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    license_key_encrypted = table.Column<string>(type: "text", nullable: true),
                    vendor = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    seats_count = table.Column<int>(type: "integer", nullable: true),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    is_perpetual = table.Column<bool>(type: "boolean", nullable: false),
                    hardware_lock_identifier = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_license_assets", x => x.id);
                    table.ForeignKey(
                        name: "fk_license_assets_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "machine_components",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    functional_slot_identifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    category = table.Column<string>(type: "text", nullable: false),
                    component_recipe_id = table.Column<Guid>(type: "uuid", nullable: true),
                    current_part_id = table.Column<Guid>(type: "uuid", nullable: true),
                    tags = table.Column<List<string>>(type: "text[]", nullable: false),
                    attributes_json = table.Column<string>(type: "text", nullable: true),
                    eplan_cad_ref_json = table.Column<string>(type: "text", nullable: true),
                    installed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_machine_components", x => x.id);
                    table.ForeignKey(
                        name: "fk_machine_components_component_recipes_component_recipe_id",
                        column: x => x.component_recipe_id,
                        principalSchema: "backend",
                        principalTable: "component_recipes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_machine_components_inventory_items_current_part_id",
                        column: x => x.current_part_id,
                        principalSchema: "backend",
                        principalTable: "inventory_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_machine_components_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "machine_delegation_bindings",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    delegation_recipe_id = table.Column<Guid>(type: "uuid", nullable: false),
                    discipline = table.Column<string>(type: "text", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    bound_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_machine_delegation_bindings", x => x.id);
                    table.ForeignKey(
                        name: "fk_machine_delegation_bindings_delegation_recipes_delegation_r",
                        column: x => x.delegation_recipe_id,
                        principalSchema: "backend",
                        principalTable: "delegation_recipes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_machine_delegation_bindings_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "machine_documents",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    document_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    document_number = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    revision = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    storage_path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    mime_type = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    file_size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    language = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    uploaded_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    uploaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_machine_documents", x => x.id);
                    table.ForeignKey(
                        name: "fk_machine_documents_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "machine_group_memberships",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    assigned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    assigned_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_machine_group_memberships", x => x.id);
                    table.ForeignKey(
                        name: "fk_machine_group_memberships_machine_groups_group_id",
                        column: x => x.group_id,
                        principalSchema: "backend",
                        principalTable: "machine_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_machine_group_memberships_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "machine_service_logs",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    timestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    author = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    entry_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    summary = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    details = table.Column<string>(type: "text", nullable: true),
                    linked_ticket_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_machine_service_logs", x => x.id);
                    table.ForeignKey(
                        name: "fk_machine_service_logs_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StationControllers",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    metadata = table.Column<JsonDocument>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_station_controllers", x => x.id);
                    table.ForeignKey(
                        name: "fk_station_controllers_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_station_controllers_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_tickets",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ticket_number = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    pending_reason = table.Column<string>(type: "text", nullable: false),
                    pending_details = table.Column<string>(type: "text", nullable: true),
                    is_escalated = table.Column<bool>(type: "boolean", nullable: false),
                    escalation_reason = table.Column<string>(type: "text", nullable: true),
                    escalated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    escalated_by = table.Column<string>(type: "text", nullable: true),
                    escalation_closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    escalation_closed_by = table.Column<string>(type: "text", nullable: true),
                    priority = table.Column<string>(type: "text", nullable: false),
                    is_line_stop = table.Column<bool>(type: "boolean", nullable: false),
                    line_stop_duration_minutes = table.Column<double>(type: "double precision", nullable: true),
                    responsible_department = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    originator_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    issue_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    external_operator_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    external_operator_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    qr_scanned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reaction_time_minutes = table.Column<double>(type: "double precision", nullable: true),
                    reserved_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    escalation_target = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    escalation_handover_state = table.Column<string>(type: "text", nullable: false),
                    escalation_level = table.Column<int>(type: "integer", nullable: false),
                    escalation_level_reached_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    telemetry_snapshot = table.Column<string>(type: "text", nullable: true),
                    tags = table.Column<string>(type: "text", nullable: true),
                    change_history = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    equipment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: true),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: true),
                    target_component_id = table.Column<Guid>(type: "uuid", nullable: true),
                    target_component_bmk = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    alarm_code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    plc_error_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    reported_error_number = table.Column<int>(type: "integer", nullable: true),
                    reported_error_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    reported_catalog_revision = table.Column<int>(type: "integer", nullable: true),
                    reported_error_version = table.Column<int>(type: "integer", nullable: true),
                    error_definition_id = table.Column<Guid>(type: "uuid", nullable: true),
                    error_definition_version = table.Column<int>(type: "integer", nullable: true),
                    error_catalog_revision = table.Column<int>(type: "integer", nullable: true),
                    error_resolution = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    controller_source = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    affected_component_ids_json = table.Column<string>(type: "text", nullable: true),
                    telemetry_probes_json = table.Column<string>(type: "text", nullable: true),
                    assigned_to = table.Column<string>(type: "text", nullable: true),
                    created_by = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sla_due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    metadata = table.Column<JsonDocument>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_maintenance_tickets", x => x.id);
                    table.ForeignKey(
                        name: "fk_maintenance_tickets_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_maintenance_tickets_inventory_items_equipment_id",
                        column: x => x.equipment_id,
                        principalSchema: "backend",
                        principalTable: "inventory_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_maintenance_tickets_machine_components_target_component_id",
                        column: x => x.target_component_id,
                        principalSchema: "backend",
                        principalTable: "machine_components",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_maintenance_tickets_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "ticket_attachments",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    maintenance_ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    comment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    storage_path = table.Column<string>(type: "text", nullable: false),
                    content_type = table.Column<string>(type: "text", nullable: true),
                    file_size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    uploaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_attachments", x => x.id);
                    table.ForeignKey(
                        name: "fk_ticket_attachments_maintenance_tickets_maintenance_ticket_id",
                        column: x => x.maintenance_ticket_id,
                        principalSchema: "backend",
                        principalTable: "maintenance_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ticket_comments",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    maintenance_ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    author = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    content = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_comments", x => x.id);
                    table.ForeignKey(
                        name: "fk_ticket_comments_maintenance_tickets_maintenance_ticket_id",
                        column: x => x.maintenance_ticket_id,
                        principalSchema: "backend",
                        principalTable: "maintenance_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ticket_escalation_events",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    level = table.Column<int>(type: "integer", nullable: false),
                    level_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    row_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    threshold_minutes = table.Column<int>(type: "integer", nullable: true),
                    target_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    target_value = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    target_label = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    recipients_json = table.Column<string>(type: "text", nullable: true),
                    handover = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    actor = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    matrix_version = table.Column<int>(type: "integer", nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_escalation_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_ticket_escalation_events_maintenance_tickets_ticket_id",
                        column: x => x.ticket_id,
                        principalSchema: "backend",
                        principalTable: "maintenance_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ticket_task_links",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    maintenance_ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: true),
                    external_key = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    external_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    url = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    status = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    status_category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    assignee = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_sync_error = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    blocks_closure = table.Column<bool>(type: "boolean", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_task_links", x => x.id);
                    table.ForeignKey(
                        name: "fk_ticket_task_links_maintenance_tickets_maintenance_ticket_id",
                        column: x => x.maintenance_ticket_id,
                        principalSchema: "backend",
                        principalTable: "maintenance_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_ticket_task_links_task_tracker_connections_connection_id",
                        column: x => x.connection_id,
                        principalSchema: "backend",
                        principalTable: "task_tracker_connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agent_crash_reports_client_pc_id_crashed_at_utc",
                schema: "backend",
                table: "agent_crash_reports",
                columns: new[] { "client_pc_id", "crashed_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_agent_crash_reports_machine_identifier",
                schema: "backend",
                table: "agent_crash_reports",
                column: "machine_identifier");

            migrationBuilder.CreateIndex(
                name: "ix_agent_crash_reports_organization_id",
                schema: "backend",
                table: "agent_crash_reports",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_agent_events_client_pc_id_source_timestamp",
                schema: "backend",
                table: "agent_events",
                columns: new[] { "client_pc_id", "source", "timestamp" });

            migrationBuilder.CreateIndex(
                name: "ix_agent_events_client_pc_id_timestamp",
                schema: "backend",
                table: "agent_events",
                columns: new[] { "client_pc_id", "timestamp" });

            migrationBuilder.CreateIndex(
                name: "ix_agent_events_level",
                schema: "backend",
                table: "agent_events",
                column: "level");

            migrationBuilder.CreateIndex(
                name: "ix_agent_events_organization_id",
                schema: "backend",
                table: "agent_events",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_alert_events_machine_id_triggered_at",
                schema: "backend",
                table: "alert_events",
                columns: new[] { "machine_id", "triggered_at" });

            migrationBuilder.CreateIndex(
                name: "ix_alert_events_organization_id_triggered_at",
                schema: "backend",
                table: "alert_events",
                columns: new[] { "organization_id", "triggered_at" });

            migrationBuilder.CreateIndex(
                name: "ix_alert_events_rule_id_machine_id_triggered_at",
                schema: "backend",
                table: "alert_events",
                columns: new[] { "rule_id", "machine_id", "triggered_at" });

            migrationBuilder.CreateIndex(
                name: "ix_alert_rules_machine_id",
                schema: "backend",
                table: "alert_rules",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_alert_rules_organization_id",
                schema: "backend",
                table: "alert_rules",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_audit_logs_entity_type",
                schema: "backend",
                table: "audit_logs",
                column: "entity_type");

            migrationBuilder.CreateIndex(
                name: "ix_audit_logs_organization_id",
                schema: "backend",
                table: "audit_logs",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_audit_logs_timestamp",
                schema: "backend",
                table: "audit_logs",
                column: "timestamp");

            migrationBuilder.CreateIndex(
                name: "ix_audit_logs_user_id",
                schema: "backend",
                table: "audit_logs",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_automation_api_keys_key_hash",
                schema: "backend",
                table: "automation_api_keys",
                column: "key_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_automation_api_keys_organization_id",
                schema: "backend",
                table: "automation_api_keys",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_client_certificates_client_pc_id",
                schema: "backend",
                table: "client_certificates",
                column: "client_pc_id");

            migrationBuilder.CreateIndex(
                name: "ix_client_certificates_common_name",
                schema: "backend",
                table: "client_certificates",
                column: "common_name");

            migrationBuilder.CreateIndex(
                name: "ix_client_certificates_organization_id",
                schema: "backend",
                table: "client_certificates",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_client_certificates_thumbprint",
                schema: "backend",
                table: "client_certificates",
                column: "thumbprint");

            migrationBuilder.CreateIndex(
                name: "ix_client_pc_metric_minutes_bucket_start",
                schema: "backend",
                table: "client_pc_metric_minutes",
                column: "bucket_start");

            migrationBuilder.CreateIndex(
                name: "ix_client_pcs_hostname",
                schema: "backend",
                table: "client_pcs",
                column: "hostname");

            migrationBuilder.CreateIndex(
                name: "ix_client_pcs_mac_address",
                schema: "backend",
                table: "client_pcs",
                column: "mac_address",
                unique: true,
                filter: "mac_address <> ''");

            migrationBuilder.CreateIndex(
                name: "ix_client_pcs_machine_identifier",
                schema: "backend",
                table: "client_pcs",
                column: "machine_identifier",
                unique: true,
                filter: "machine_identifier IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_client_pcs_organization_id",
                schema: "backend",
                table: "client_pcs",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_client_pcs_system_metadata",
                schema: "backend",
                table: "client_pcs",
                column: "system_metadata")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_component_part_histories_component_id",
                schema: "backend",
                table: "component_part_histories",
                column: "component_id");

            migrationBuilder.CreateIndex(
                name: "ix_component_part_histories_machine_id",
                schema: "backend",
                table: "component_part_histories",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_component_part_histories_swapped_at",
                schema: "backend",
                table: "component_part_histories",
                column: "swapped_at");

            migrationBuilder.CreateIndex(
                name: "ix_component_recipes_extends_recipe_id",
                schema: "backend",
                table: "component_recipes",
                column: "extends_recipe_id");

            migrationBuilder.CreateIndex(
                name: "ix_component_recipes_organization_id_recipe_code",
                schema: "backend",
                table: "component_recipes",
                columns: new[] { "organization_id", "recipe_code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_component_telemetry_bindings_component_id_metric",
                schema: "backend",
                table: "component_telemetry_bindings",
                columns: new[] { "component_id", "metric" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_component_telemetry_bindings_machine_id",
                schema: "backend",
                table: "component_telemetry_bindings",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_delegation_machine_groups_delegation_recipe_id_machine_grou",
                schema: "backend",
                table: "delegation_machine_groups",
                columns: new[] { "delegation_recipe_id", "machine_group_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_delegation_machine_groups_machine_group_id",
                schema: "backend",
                table: "delegation_machine_groups",
                column: "machine_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_delegation_maintenance_groups_delegation_recipe_id_maintena",
                schema: "backend",
                table: "delegation_maintenance_groups",
                columns: new[] { "delegation_recipe_id", "maintenance_group_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_delegation_maintenance_groups_maintenance_group_id",
                schema: "backend",
                table: "delegation_maintenance_groups",
                column: "maintenance_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_delegation_recipes_escalation_group_id",
                schema: "backend",
                table: "delegation_recipes",
                column: "escalation_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_delegation_recipes_organization_id",
                schema: "backend",
                table: "delegation_recipes",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_delegation_recipes_primary_personnel_group_id",
                schema: "backend",
                table: "delegation_recipes",
                column: "primary_personnel_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_diagnostic_snapshots_client_pc_id_captured_at_utc",
                schema: "backend",
                table: "diagnostic_snapshots",
                columns: new[] { "client_pc_id", "captured_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_diagnostic_snapshots_organization_id",
                schema: "backend",
                table: "diagnostic_snapshots",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_equipment_interconnects_metadata",
                schema: "backend",
                table: "equipment_interconnects",
                column: "metadata")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_equipment_interconnects_source_equipment_id",
                schema: "backend",
                table: "equipment_interconnects",
                column: "source_equipment_id");

            migrationBuilder.CreateIndex(
                name: "ix_equipment_interconnects_target_equipment_id",
                schema: "backend",
                table: "equipment_interconnects",
                column: "target_equipment_id");

            migrationBuilder.CreateIndex(
                name: "ix_error_catalog_revisions_organization_key_revision",
                schema: "backend",
                table: "error_catalog_revisions",
                columns: new[] { "organization_key", "revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_escalation_matrix_versions_organization_key_version",
                schema: "backend",
                table: "escalation_matrix_versions",
                columns: new[] { "organization_key", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_floor_plans_name",
                schema: "backend",
                table: "floor_plans",
                column: "name");

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_category",
                schema: "backend",
                table: "generic_templates",
                column: "category");

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_code",
                schema: "backend",
                table: "generic_templates",
                column: "code");

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_extends_template_id",
                schema: "backend",
                table: "generic_templates",
                column: "extends_template_id");

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_organization_id",
                schema: "backend",
                table: "generic_templates",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_organization_id_code",
                schema: "backend",
                table: "generic_templates",
                columns: new[] { "organization_id", "code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_template_type",
                schema: "backend",
                table: "generic_templates",
                column: "template_type");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_asset_templates_organization_id_key",
                schema: "backend",
                table: "inventory_asset_templates",
                columns: new[] { "organization_id", "key" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_inventory_item_tags_tag_id",
                schema: "backend",
                table: "inventory_item_tags",
                column: "tag_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_client_pc_id",
                schema: "backend",
                table: "inventory_items",
                column: "client_pc_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_machine_id",
                schema: "backend",
                table: "inventory_items",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_manufacturer_id",
                schema: "backend",
                table: "inventory_items",
                column: "manufacturer_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_metadata",
                schema: "backend",
                table: "inventory_items",
                column: "metadata")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_organization_id_external_id",
                schema: "backend",
                table: "inventory_items",
                columns: new[] { "organization_id", "external_id" });

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_parent_id",
                schema: "backend",
                table: "inventory_items",
                column: "parent_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_supplier_id",
                schema: "backend",
                table: "inventory_items",
                column: "supplier_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_template_id",
                schema: "backend",
                table: "inventory_items",
                column: "template_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_spare_part_policies_organization_id_key",
                schema: "backend",
                table: "inventory_spare_part_policies",
                columns: new[] { "organization_id", "key" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_inventory_spare_part_policies_part_id",
                schema: "backend",
                table: "inventory_spare_part_policies",
                column: "part_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_suppliers_organization_id_key",
                schema: "backend",
                table: "inventory_suppliers",
                columns: new[] { "organization_id", "key" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_inventory_usage_records_inventory_item_id_performed_at",
                schema: "backend",
                table: "inventory_usage_records",
                columns: new[] { "inventory_item_id", "performed_at" });

            migrationBuilder.CreateIndex(
                name: "ix_inventory_usage_records_organization_id",
                schema: "backend",
                table: "inventory_usage_records",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_usage_records_performed_at",
                schema: "backend",
                table: "inventory_usage_records",
                column: "performed_at");

            migrationBuilder.CreateIndex(
                name: "ix_item_responsibilities_responsible_teams_id",
                schema: "backend",
                table: "ItemResponsibilities",
                column: "responsible_teams_id");

            migrationBuilder.CreateIndex(
                name: "ix_license_assets_machine_id",
                schema: "backend",
                table: "license_assets",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_lua_access_requests_organization_id_status",
                schema: "backend",
                table: "lua_access_requests",
                columns: new[] { "organization_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_lua_access_requests_requested_by_user_id",
                schema: "backend",
                table: "lua_access_requests",
                column: "requested_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_lua_access_requests_script_id_status",
                schema: "backend",
                table: "lua_access_requests",
                columns: new[] { "script_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ux_lua_access_requests_open",
                schema: "backend",
                table: "lua_access_requests",
                columns: new[] { "script_id", "right" },
                unique: true,
                filter: "status IN ('Pending', 'Approved')");

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_runs_organization_id",
                schema: "backend",
                table: "lua_script_runs",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_runs_script_id_started_at",
                schema: "backend",
                table: "lua_script_runs",
                columns: new[] { "script_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_runs_started_at",
                schema: "backend",
                table: "lua_script_runs",
                column: "started_at");

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_schedules_enabled_next_run_at",
                schema: "backend",
                table: "lua_script_schedules",
                columns: new[] { "enabled", "next_run_at" });

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_schedules_organization_id",
                schema: "backend",
                table: "lua_script_schedules",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_lua_scripts_organization_id",
                schema: "backend",
                table: "lua_scripts",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_lua_scripts_trigger_type_is_active",
                schema: "backend",
                table: "lua_scripts",
                columns: new[] { "trigger_type", "is_active" });

            migrationBuilder.CreateIndex(
                name: "ix_machine_components_component_recipe_id",
                schema: "backend",
                table: "machine_components",
                column: "component_recipe_id");

            migrationBuilder.CreateIndex(
                name: "ix_machine_components_current_part_id",
                schema: "backend",
                table: "machine_components",
                column: "current_part_id");

            migrationBuilder.CreateIndex(
                name: "ix_machine_components_machine_id_functional_slot_identifier",
                schema: "backend",
                table: "machine_components",
                columns: new[] { "machine_id", "functional_slot_identifier" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_machine_delegation_bindings_delegation_recipe_id",
                schema: "backend",
                table: "machine_delegation_bindings",
                column: "delegation_recipe_id");

            migrationBuilder.CreateIndex(
                name: "ix_machine_delegation_bindings_machine_id_delegation_recipe_id",
                schema: "backend",
                table: "machine_delegation_bindings",
                columns: new[] { "machine_id", "delegation_recipe_id", "discipline" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_machine_documents_machine_id",
                schema: "backend",
                table: "machine_documents",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_machine_group_memberships_group_id_machine_id",
                schema: "backend",
                table: "machine_group_memberships",
                columns: new[] { "group_id", "machine_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_machine_group_memberships_machine_id",
                schema: "backend",
                table: "machine_group_memberships",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_machine_groups_parent_id",
                schema: "backend",
                table: "machine_groups",
                column: "parent_id");

            migrationBuilder.CreateIndex(
                name: "ix_machine_service_logs_machine_id",
                schema: "backend",
                table: "machine_service_logs",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_machine_service_logs_timestamp",
                schema: "backend",
                table: "machine_service_logs",
                column: "timestamp");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_assigned_to",
                schema: "backend",
                table: "maintenance_tickets",
                column: "assigned_to");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_client_pc_id",
                schema: "backend",
                table: "maintenance_tickets",
                column: "client_pc_id");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_created_at",
                schema: "backend",
                table: "maintenance_tickets",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_equipment_id",
                schema: "backend",
                table: "maintenance_tickets",
                column: "equipment_id");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_error_definition_id_error_definition_ve",
                schema: "backend",
                table: "maintenance_tickets",
                columns: new[] { "error_definition_id", "error_definition_version" });

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_is_escalated",
                schema: "backend",
                table: "maintenance_tickets",
                column: "is_escalated");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_is_line_stop",
                schema: "backend",
                table: "maintenance_tickets",
                column: "is_line_stop");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_machine_id",
                schema: "backend",
                table: "maintenance_tickets",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_metadata",
                schema: "backend",
                table: "maintenance_tickets",
                column: "metadata")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_organization_id",
                schema: "backend",
                table: "maintenance_tickets",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_organization_id_ticket_number",
                schema: "backend",
                table: "maintenance_tickets",
                columns: new[] { "organization_id", "ticket_number" },
                unique: true,
                filter: "ticket_number IS NOT NULL")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_priority",
                schema: "backend",
                table: "maintenance_tickets",
                column: "priority");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_responsible_department",
                schema: "backend",
                table: "maintenance_tickets",
                column: "responsible_department");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_status",
                schema: "backend",
                table: "maintenance_tickets",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_target_component_id",
                schema: "backend",
                table: "maintenance_tickets",
                column: "target_component_id");

            migrationBuilder.CreateIndex(
                name: "ix_malformed_telemetry_quarantine_ingestion_channel",
                schema: "backend",
                table: "malformed_telemetry_quarantine",
                column: "ingestion_channel");

            migrationBuilder.CreateIndex(
                name: "ix_malformed_telemetry_quarantine_organization_id",
                schema: "backend",
                table: "malformed_telemetry_quarantine",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_malformed_telemetry_quarantine_quarantined_at",
                schema: "backend",
                table: "malformed_telemetry_quarantine",
                column: "quarantined_at");

            migrationBuilder.CreateIndex(
                name: "ix_manufacturers_name",
                schema: "backend",
                table: "manufacturers",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ou_certificate_rules_organization_id",
                schema: "backend",
                table: "ou_certificate_rules",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_ou_certificate_rules_ou_path",
                schema: "backend",
                table: "ou_certificate_rules",
                column: "ou_path");

            migrationBuilder.CreateIndex(
                name: "ix_pc_responsibilities_responsible_teams_id",
                schema: "backend",
                table: "PcResponsibilities",
                column: "responsible_teams_id");

            migrationBuilder.CreateIndex(
                name: "ix_personnel_group_members_personnel_group_id_user_id",
                schema: "backend",
                table: "personnel_group_members",
                columns: new[] { "personnel_group_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_personnel_skills_organization_id",
                schema: "backend",
                table: "personnel_skills",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_personnel_skills_skill_id",
                schema: "backend",
                table: "personnel_skills",
                column: "skill_id");

            migrationBuilder.CreateIndex(
                name: "ix_personnel_skills_user_id_skill_id",
                schema: "backend",
                table: "personnel_skills",
                columns: new[] { "user_id", "skill_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_plugin_packages_organization_id",
                schema: "backend",
                table: "plugin_packages",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_queued_agent_commands_client_pc_id",
                schema: "backend",
                table: "queued_agent_commands",
                column: "client_pc_id");

            migrationBuilder.CreateIndex(
                name: "ix_queued_agent_commands_organization_id",
                schema: "backend",
                table: "queued_agent_commands",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_responsible_teams_name",
                schema: "backend",
                table: "responsible_teams",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_schema_version_manifest_schema_version",
                schema: "backend",
                table: "schema_version_manifest",
                column: "schema_version");

            migrationBuilder.CreateIndex(
                name: "ix_security_group_mappings_group_identifier",
                schema: "backend",
                table: "security_group_mappings",
                column: "group_identifier");

            migrationBuilder.CreateIndex(
                name: "ix_security_group_mappings_organization_id",
                schema: "backend",
                table: "security_group_mappings",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_security_group_members_security_group_id_user_id",
                schema: "backend",
                table: "security_group_members",
                columns: new[] { "security_group_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_security_groups_parent_group_id",
                schema: "backend",
                table: "security_groups",
                column: "parent_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_shift_absences_organization_id",
                schema: "backend",
                table: "shift_absences",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_skill_definitions_organization_id_code",
                schema: "backend",
                table: "skill_definitions",
                columns: new[] { "organization_id", "code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_software_assets_hardware_component_id",
                schema: "backend",
                table: "software_assets",
                column: "hardware_component_id");

            migrationBuilder.CreateIndex(
                name: "ix_station_telemetry_minutes_bucket_start",
                schema: "backend",
                table: "station_telemetry_minutes",
                column: "bucket_start");

            migrationBuilder.CreateIndex(
                name: "ix_station_controllers_client_pc_id",
                schema: "backend",
                table: "StationControllers",
                column: "client_pc_id");

            migrationBuilder.CreateIndex(
                name: "ix_station_controllers_machine_id_client_pc_id",
                schema: "backend",
                table: "StationControllers",
                columns: new[] { "machine_id", "client_pc_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_station_controllers_metadata",
                schema: "backend",
                table: "StationControllers",
                column: "metadata")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_stations_business_unit_group_id",
                schema: "backend",
                table: "stations",
                column: "business_unit_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_stations_line_group_id",
                schema: "backend",
                table: "stations",
                column: "line_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_stations_parent_machine_id",
                schema: "backend",
                table: "stations",
                column: "parent_machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_stations_project_group_id",
                schema: "backend",
                table: "stations",
                column: "project_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_stations_sub_line_group_id",
                schema: "backend",
                table: "stations",
                column: "sub_line_group_id");

            migrationBuilder.CreateIndex(
                name: "ix_stored_files_kind_owner_id",
                schema: "backend",
                table: "stored_files",
                columns: new[] { "kind", "owner_id" });

            migrationBuilder.CreateIndex(
                name: "ix_stored_files_organization_id",
                schema: "backend",
                table: "stored_files",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_suppliers_name",
                schema: "backend",
                table: "suppliers",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_system_settings_category",
                schema: "backend",
                table: "system_settings",
                column: "category");

            migrationBuilder.CreateIndex(
                name: "ix_task_board_tasks_organization_id",
                schema: "backend",
                table: "task_board_tasks",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_task_board_tasks_organization_id_task_key",
                schema: "backend",
                table: "task_board_tasks",
                columns: new[] { "organization_id", "task_key" },
                unique: true,
                filter: "task_key IS NOT NULL")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_task_board_tasks_status",
                schema: "backend",
                table: "task_board_tasks",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_task_tracker_connections_enabled_next_poll_at",
                schema: "backend",
                table: "task_tracker_connections",
                columns: new[] { "enabled", "next_poll_at" });

            migrationBuilder.CreateIndex(
                name: "ix_task_tracker_connections_organization_id",
                schema: "backend",
                table: "task_tracker_connections",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_technician_rules_organization_id",
                schema: "backend",
                table: "technician_rules",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_attachments_maintenance_ticket_id",
                schema: "backend",
                table: "ticket_attachments",
                column: "maintenance_ticket_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_comments_maintenance_ticket_id",
                schema: "backend",
                table: "ticket_comments",
                column: "maintenance_ticket_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_template_versions_organization_id_catalog_revi",
                schema: "backend",
                table: "ticket_error_template_versions",
                columns: new[] { "organization_id", "catalog_revision" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_template_versions_organization_id_error_code",
                schema: "backend",
                table: "ticket_error_template_versions",
                columns: new[] { "organization_id", "error_code" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_template_versions_organization_id_numeric_code",
                schema: "backend",
                table: "ticket_error_template_versions",
                columns: new[] { "organization_id", "numeric_code" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_template_versions_template_id_version",
                schema: "backend",
                table: "ticket_error_template_versions",
                columns: new[] { "template_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_templates_organization_id_error_code",
                schema: "backend",
                table: "ticket_error_templates",
                columns: new[] { "organization_id", "error_code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_templates_organization_id_numeric_code",
                schema: "backend",
                table: "ticket_error_templates",
                columns: new[] { "organization_id", "numeric_code" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_escalation_events_organization_id_occurred_at",
                schema: "backend",
                table: "ticket_escalation_events",
                columns: new[] { "organization_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_escalation_events_ticket_id_occurred_at",
                schema: "backend",
                table: "ticket_escalation_events",
                columns: new[] { "ticket_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ux_ticket_escalation_events_matrix_level",
                schema: "backend",
                table: "ticket_escalation_events",
                columns: new[] { "ticket_id", "level" },
                unique: true,
                filter: "source = 'Matrix' AND action = 'Escalated'");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_connection_id",
                schema: "backend",
                table: "ticket_task_links",
                column: "connection_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_maintenance_ticket_id",
                schema: "backend",
                table: "ticket_task_links",
                column: "maintenance_ticket_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_maintenance_ticket_id_provider_connection",
                schema: "backend",
                table: "ticket_task_links",
                columns: new[] { "maintenance_ticket_id", "provider", "connection_id", "external_key" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_organization_id",
                schema: "backend",
                table: "ticket_task_links",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_provider_connection_id_external_key",
                schema: "backend",
                table: "ticket_task_links",
                columns: new[] { "provider", "connection_id", "external_key" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_provider_external_id",
                schema: "backend",
                table: "ticket_task_links",
                columns: new[] { "provider", "external_id" });

            migrationBuilder.CreateIndex(
                name: "ix_trusted_ca_certificates_source_status",
                schema: "backend",
                table: "trusted_ca_certificates",
                columns: new[] { "source", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_trusted_ca_certificates_thumbprint",
                schema: "backend",
                table: "trusted_ca_certificates",
                column: "thumbprint");

            migrationBuilder.AddForeignKey(
                name: "fk_component_part_histories_machine_components_component_id",
                schema: "backend",
                table: "component_part_histories",
                column: "component_id",
                principalSchema: "backend",
                principalTable: "machine_components",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_component_telemetry_bindings_machine_components_component_id",
                schema: "backend",
                table: "component_telemetry_bindings",
                column: "component_id",
                principalSchema: "backend",
                principalTable: "machine_components",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_component_telemetry_bindings_stations_machine_id",
                schema: "backend",
                table: "component_telemetry_bindings",
                column: "machine_id",
                principalSchema: "backend",
                principalTable: "stations",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_equipment_interconnects_inventory_items_source_equipment_id",
                schema: "backend",
                table: "equipment_interconnects",
                column: "source_equipment_id",
                principalSchema: "backend",
                principalTable: "inventory_items",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_equipment_interconnects_inventory_items_target_equipment_id",
                schema: "backend",
                table: "equipment_interconnects",
                column: "target_equipment_id",
                principalSchema: "backend",
                principalTable: "inventory_items",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_hardware_assets_inventory_items_id",
                schema: "backend",
                table: "hardware_assets",
                column: "id",
                principalSchema: "backend",
                principalTable: "inventory_items",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_inventory_items_stations_machine_id",
                schema: "backend",
                table: "inventory_items",
                column: "machine_id",
                principalSchema: "backend",
                principalTable: "stations",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            // Hand-written objects below: EF's model cannot express them (an extension's operator-class indexes,
            // PL/pgSQL functions and triggers), so they are not in the snapshot. They run last, after every table.

            // Column defaults the old migration chain left behind (fill values for rows that existed when a NOT NULL
            // column was added); the model does not declare them, raw-SQL writers such as the dev seed rely on them.
            foreach (var sql in LegacyColumnDefaults.SetDefaultSql())
            {
                migrationBuilder.Sql(sql);
            }

            // Global search: pg_trgm and GIN trigram indexes on the columns the search matches with ILIKE.
            migrationBuilder.Sql(TrigramSearchIndexes.CreateExtensionSql);
            foreach (var sql in TrigramSearchIndexes.CreateIndexSql("inventory_items", TrigramSearchIndexes.InventoryIndexes))
            {
                migrationBuilder.Sql(sql);
            }
            foreach (var sql in TrigramSearchIndexes.CreateIndexSql("maintenance_tickets", TrigramSearchIndexes.TicketIndexes))
            {
                migrationBuilder.Sql(sql);
            }

            // Ticket numbers for inserts that bypass EF (needs maintenance_tickets and ticket_number_counters).
            migrationBuilder.Sql(TicketNumberTrigger.CreateSql);

            // An inventory item's template is shared or of the item's organization (needs inventory_asset_templates).
            migrationBuilder.Sql(InventoryItemTemplateTenantGuard.CreateSql);

            // audit_logs is append-only except for the retention job.
            migrationBuilder.Sql(AuditLogAppendOnlyTrigger.CreateSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Hand-written objects first (see the end of Up). pg_trgm stays installed, as before the squash: other
            // objects may depend on it. The legacy column defaults go with their tables.
            migrationBuilder.Sql(AuditLogAppendOnlyTrigger.DropSql);
            migrationBuilder.Sql(InventoryItemTemplateTenantGuard.DropSql);
            migrationBuilder.Sql(TicketNumberTrigger.DropSql);
            foreach (var sql in TrigramSearchIndexes.DropIndexSql(TrigramSearchIndexes.TicketIndexes.Concat(TrigramSearchIndexes.InventoryIndexes)))
            {
                migrationBuilder.Sql(sql);
            }

            migrationBuilder.DropForeignKey(
                name: "fk_inventory_items_client_pcs_client_pc_id",
                schema: "backend",
                table: "inventory_items");

            migrationBuilder.DropForeignKey(
                name: "fk_inventory_items_stations_machine_id",
                schema: "backend",
                table: "inventory_items");

            migrationBuilder.DropTable(
                name: "ad_ou_governances",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "agent_crash_reports",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "agent_events",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "alert_events",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "alert_rules",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "audit_logs",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "automation_api_keys",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "client_certificates",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "client_pc_metric_minutes",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "component_part_histories",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "component_telemetry_bindings",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "delegation_machine_groups",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "delegation_maintenance_groups",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "diagnostic_snapshots",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "equipment_interconnects",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "error_catalog_revisions",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "escalation_matrix_versions",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "escalation_runner_leases",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "floor_plan_anchor",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "floor_plans",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "functional_settings",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "generic_templates",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "inventory_item_tags",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "inventory_spare_part_policies",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "inventory_suppliers",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "inventory_usage_records",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ItemResponsibilities",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "license_assets",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "lua_access_requests",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "lua_script_runs",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "lua_script_schedules",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "machine_delegation_bindings",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "machine_documents",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "machine_group_memberships",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "machine_service_logs",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "malformed_telemetry_quarantine",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "organization_settings",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ou_certificate_rules",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "pc_hardware",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "PcResponsibilities",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "personnel_group_members",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "personnel_skills",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "plugin_packages",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "queued_agent_commands",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "schema_version_manifest",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "security_group_mappings",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "security_group_members",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "shift_absences",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "software_components",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "station_telemetry_minutes",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "StationControllers",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "stored_files",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "system_settings",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "task_board_tasks",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "technician_rules",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_attachments",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_comments",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_error_template_versions",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_error_templates",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_escalation_events",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_number_counters",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_task_links",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "trusted_ca_certificates",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "user_roles",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "known_tags",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "lua_scripts",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "delegation_recipes",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "responsible_teams",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "skill_definitions",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "security_groups",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "software_assets",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "maintenance_tickets",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "task_tracker_connections",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "personnel_groups",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "hardware_assets",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "machine_components",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "component_recipes",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "client_pcs",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "stations",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "inventory_items",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "machine_groups",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "inventory_asset_templates",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "manufacturers",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "suppliers",
                schema: "backend");
        }
    }
}
