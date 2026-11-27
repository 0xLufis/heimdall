using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class ClientCertificateRecordConfiguration : IEntityTypeConfiguration<ClientCertificateRecord>
{
    public void Configure(EntityTypeBuilder<ClientCertificateRecord> builder)
    {
        builder.ToTable("client_certificates");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.Thumbprint);
        builder.HasIndex(e => e.CommonName);
        builder.HasIndex(e => e.ClientPcId);
        builder.HasIndex(e => e.OrganizationId);
        builder.Property(e => e.PrivateKeyPem).HasConversion(new EncryptedStringConverter());
    }
}

internal sealed class TrustedCaCertificateConfiguration : IEntityTypeConfiguration<TrustedCaCertificate>
{
    public void Configure(EntityTypeBuilder<TrustedCaCertificate> builder)
    {
        builder.ToTable("trusted_ca_certificates");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.Thumbprint);
        builder.HasIndex(e => new { e.Source, e.Status });
        builder.Property(e => e.PrivateKeyPem).HasConversion(new EncryptedStringConverter());
    }
}

internal sealed class OuCertificateRuleConfiguration : IEntityTypeConfiguration<OuCertificateRule>
{
    public void Configure(EntityTypeBuilder<OuCertificateRule> builder)
    {
        builder.ToTable("ou_certificate_rules");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.OuPath);
        builder.HasIndex(e => e.OrganizationId);
    }
}

internal sealed class MqttDevicePinConfiguration : IEntityTypeConfiguration<MqttDevicePin>
{
    public void Configure(EntityTypeBuilder<MqttDevicePin> builder)
    {
        builder.ToTable("mqtt_device_pins");
        builder.HasKey(e => e.MachineIdentifier);
    }
}
