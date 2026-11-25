using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class MachineDelegationBindingConfiguration : IEntityTypeConfiguration<MachineDelegationBinding>
{
    public void Configure(EntityTypeBuilder<MachineDelegationBinding> builder)
    {
        builder.ToTable("machine_delegation_bindings");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.MachineId, e.DelegationRecipeId, e.Discipline }).IsUnique();
        builder.Property(e => e.Discipline).HasConversion<string>();

        builder.HasOne(e => e.DelegationRecipe)
               .WithMany(r => r.Bindings)
               .HasForeignKey(e => e.DelegationRecipeId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class DelegationRecipeConfiguration : IEntityTypeConfiguration<DelegationRecipe>
{
    public void Configure(EntityTypeBuilder<DelegationRecipe> builder)
    {
        builder.ToTable("delegation_recipes");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Discipline).HasConversion<string>();

        builder.HasOne(e => e.PrimaryPersonnelGroup)
               .WithMany()
               .HasForeignKey(e => e.PrimaryPersonnelGroupId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.EscalationGroup)
               .WithMany()
               .HasForeignKey(e => e.EscalationGroupId)
               .OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class SkillDefinitionConfiguration : IEntityTypeConfiguration<SkillDefinition>
{
    public void Configure(EntityTypeBuilder<SkillDefinition> builder)
    {
        builder.ToTable("skill_definitions");
        builder.HasKey(e => e.Id);
        // Codes are unique per organization (shared entries: one null-organization scope).
        builder.HasIndex(e => new { e.OrganizationId, e.Code }).IsUnique().AreNullsDistinct(false);
        builder.Property(e => e.Category).HasConversion<string>();
    }
}

internal sealed class PersonnelSkillConfiguration : IEntityTypeConfiguration<PersonnelSkill>
{
    public void Configure(EntityTypeBuilder<PersonnelSkill> builder)
    {
        builder.ToTable("personnel_skills");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.OrganizationId);
        builder.HasIndex(e => new { e.UserId, e.SkillId }).IsUnique();

        builder.HasOne(e => e.Skill)
               .WithMany()
               .HasForeignKey(e => e.SkillId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PersonnelGroupConfiguration : IEntityTypeConfiguration<PersonnelGroup>
{
    public void Configure(EntityTypeBuilder<PersonnelGroup> builder)
    {
        builder.ToTable("personnel_groups");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Discipline).HasConversion<string>();

        builder.HasMany(e => e.Members)
               .WithOne(m => m.PersonnelGroup)
               .HasForeignKey(m => m.PersonnelGroupId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PersonnelGroupMemberConfiguration : IEntityTypeConfiguration<PersonnelGroupMember>
{
    public void Configure(EntityTypeBuilder<PersonnelGroupMember> builder)
    {
        builder.ToTable("personnel_group_members");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.PersonnelGroupId, e.UserId }).IsUnique();
    }
}

internal sealed class SecurityGroupConfiguration : IEntityTypeConfiguration<SecurityGroup>
{
    public void Configure(EntityTypeBuilder<SecurityGroup> builder)
    {
        builder.ToTable("security_groups");
        builder.HasKey(e => e.Id);

        builder.HasOne(e => e.ParentGroup)
               .WithMany()
               .HasForeignKey(e => e.ParentGroupId)
               .OnDelete(DeleteBehavior.Restrict);

        builder.HasMany(e => e.Members)
               .WithOne(m => m.SecurityGroup)
               .HasForeignKey(m => m.SecurityGroupId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class SecurityGroupMemberConfiguration : IEntityTypeConfiguration<SecurityGroupMember>
{
    public void Configure(EntityTypeBuilder<SecurityGroupMember> builder)
    {
        builder.ToTable("security_group_members");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.SecurityGroupId, e.UserId }).IsUnique();
    }
}

internal sealed class FunctionalSettingConfiguration : IEntityTypeConfiguration<FunctionalSetting>
{
    public void Configure(EntityTypeBuilder<FunctionalSetting> builder)
    {
        builder.ToTable("functional_settings");
        builder.HasKey(e => e.Key);
    }
}

internal sealed class MachineGroupMembershipConfiguration : IEntityTypeConfiguration<MachineGroupMembership>
{
    public void Configure(EntityTypeBuilder<MachineGroupMembership> builder)
    {
        builder.ToTable("machine_group_memberships");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.GroupId, e.MachineId }).IsUnique();

        builder.HasOne(e => e.Group)
               .WithMany(g => g.Memberships)
               .HasForeignKey(e => e.GroupId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(e => e.Machine)
               .WithMany()
               .HasForeignKey(e => e.MachineId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>Join rows: a delegation recipe refers to one or more maintenance groups.</summary>
internal sealed class DelegationMaintenanceGroupConfiguration : IEntityTypeConfiguration<DelegationMaintenanceGroup>
{
    public void Configure(EntityTypeBuilder<DelegationMaintenanceGroup> builder)
    {
        builder.ToTable("delegation_maintenance_groups");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.DelegationRecipeId, e.MaintenanceGroupId }).IsUnique();

        builder.HasOne(e => e.DelegationRecipe)
               .WithMany(r => r.MaintenanceGroups)
               .HasForeignKey(e => e.DelegationRecipeId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(e => e.MaintenanceGroup)
               .WithMany()
               .HasForeignKey(e => e.MaintenanceGroupId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>Join rows: a delegation recipe refers to one or more machine groups.</summary>
internal sealed class DelegationMachineGroupConfiguration : IEntityTypeConfiguration<DelegationMachineGroup>
{
    public void Configure(EntityTypeBuilder<DelegationMachineGroup> builder)
    {
        builder.ToTable("delegation_machine_groups");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.DelegationRecipeId, e.MachineGroupId }).IsUnique();

        builder.HasOne(e => e.DelegationRecipe)
               .WithMany(r => r.MachineGroups)
               .HasForeignKey(e => e.DelegationRecipeId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(e => e.MachineGroup)
               .WithMany()
               .HasForeignKey(e => e.MachineGroupId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}
