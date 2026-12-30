using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public class RegistroAccesoConfiguration : IEntityTypeConfiguration<RegistroAcceso>
{
    /// <summary>El disparador <c>TR_RegistrosAcceso_Participacion</c> rechaza con este mismo nombre de restricción.</summary>
    public const string FkParticipacion = "FK_RegistrosAcceso_ParticipacionContratoAcceso";

    public void Configure(EntityTypeBuilder<RegistroAcceso> builder)
    {
        builder.ToTable("RegistrosAcceso", t =>
        {
            // Como CK_CredencialesAcceso_OrigenEnOtroTenant: el Trabajador es de otro Tenant.
            t.HasCheckConstraint("CK_RegistrosAcceso_OrigenEnOtroTenant", "\"TenantOrigenId\" <> \"TenantId\"");
            // Repiten los enum TipoRegistroAcceso, MedioRegistroAcceso y VeredictoRegistroAcceso para una escritura que se salte el dominio.
            // Sin SalidaAutomatica: la base no la admite hasta que AF-10 fije su Medio y su actor y amplíe esta lista.
            t.HasCheckConstraint("CK_RegistrosAcceso_TipoValido", """
                ("Tipo" IN ('Entrada', 'Salida') AND "EntradaRectificadaId" IS NULL)
                OR ("Tipo" = 'Rectificacion' AND "Medio" = 'Manual' AND "EntradaRectificadaId" IS NOT NULL
                    AND "RegistradoPorUsuarioId" IS NOT NULL AND "VeredictoAlRegistrar" = 'NoAutorizado')
                """.ReplaceLineEndings("\n"));
            t.HasCheckConstraint("CK_RegistrosAcceso_MedioValido", "\"Medio\" IN ('PorteriaWeb', 'SinConexion', 'LectorTercero', 'Manual')");
            t.HasCheckConstraint(
                "CK_RegistrosAcceso_VeredictoValido", "\"VeredictoAlRegistrar\" IN ('Autorizado', 'AutorizadoEnTolerancia', 'NoAutorizado')");
            // Exactamente uno de los dos registra. La salida automática (AF-10), que no tiene ninguno, queda fuera hasta que
            // AF-10 fije su Medio y su actor y cambie esta restricción en su migración.
            t.HasCheckConstraint(
                "CK_RegistrosAcceso_QuienRegistraUnoSolo", "num_nonnulls(\"RegistradoPorUsuarioId\", \"PuntoDeAccesoId\") = 1");
            t.HasCheckConstraint(
                "CK_RegistrosAcceso_SinConexionConFechaDeDatos", "\"Medio\" <> 'SinConexion' OR \"FechaDatosInstantaneaUtc\" IS NOT NULL");
            // IN-44, parte 2b2: toda fila cita una participación. La columna admite nulo en el modelo porque la rellena
            // TR_RegistrosAcceso_Participacion (el CHECK se evalúa después del disparador), y la FK hacia la participación no
            // comprueba nada con la columna en NULL: sin este CHECK, la coherencia de la Empresa contratista dependería solo
            // de que el disparador esté activo.
            t.HasCheckConstraint("CK_RegistrosAcceso_ConParticipacion", "\"ParticipacionContratoAccesoId\" IS NOT NULL");
        });
        builder.HasKey(r => r.Id);
        builder.HasIndex(r => new { r.TenantId, r.EntradaRectificadaId }).IsUnique()
            .HasFilter("\"EntradaRectificadaId\" IS NOT NULL")
            .HasDatabaseName("UX_RegistrosAcceso_Rectificacion");


        builder.Property(r => r.SujetoNombre).IsRequired().HasMaxLength(RegistroAcceso.LongitudMaximaSujetoNombre);
        builder.Property(r => r.Tipo).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(r => r.Medio).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(r => r.VeredictoAlRegistrar).HasConversion<string>().HasMaxLength(30).IsRequired();
        builder.Property(r => r.HoraCorregida).HasDefaultValue(false);

        // La bitácora se lee por Centro y rango de horas (AF-08, AF-10).
        builder.HasIndex(r => new { r.TenantId, r.CentroId, r.OcurridoEnUtc })
            .HasDatabaseName("IX_RegistrosAcceso_TenantId_CentroId_OcurridoEnUtc");
        // La bitácora empareja cada entrada con el movimiento siguiente del mismo Trabajador en el mismo Centro.
        builder.HasIndex(r => new { r.TenantId, r.CentroId, r.TenantOrigenId, r.TrabajadorOrigenId, r.OcurridoEnUtc })
            .HasDatabaseName("IX_RegistrosAcceso_CronologiaPorTrabajador");
        // La barrera real contra un evento repetido (reintento de la portería o lote sin conexión reenviado): el comando de
        // AF-06b captura el 23505 y devuelve la fila ya escrita.
        builder.HasIndex(r => new { r.TenantId, r.ClaveIdempotencia }).IsUnique()
            .HasDatabaseName("IX_RegistrosAcceso_TenantId_ClaveIdempotencia");

        // Compuestas con TenantId: un Centro, contrato, Empresa o credencial de otro Tenant es irrepresentable en la base.
        builder.HasOne<Centro>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.EmpresaContratistaId })
            .HasPrincipalKey(e => new { e.TenantId, e.Id })
            .OnDelete(DeleteBehavior.Restrict);
        // El lugar y la procedencia no son copias libres: la FK del contrato incluye su Centro, la de la participación su
        // contrato y su Empresa contratista, y la de la credencial su Tenant TEC y su Trabajador de origen. Una fila no puede
        // decir que el Trabajador B del Tenant TEC Z entró con la credencial del Trabajador A, ni en un Centro que no es el
        // del contrato, ni por una Empresa contratista que no participa en él; importa porque la fila no se corrige (solo
        // inserción) y la lectura del Tenant TEC (AF-15) filtra por TenantOrigenId. Las columnas de cada clave principal no
        // cambian tras crear el contrato, la participación o la credencial.
        builder.HasOne<ContratoAcceso>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.ContratoAccesoId, r.CentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id, c.CentroId })
            .OnDelete(DeleteBehavior.Restrict);
        // IN-44, parte 2b2: la Empresa contratista del registro es la de una participación del contrato, no ya la de la
        // columna de compatibilidad ContratosAcceso.EmpresaContratistaId. Desde la parte 2c2 la escribe el
        // dominio (la entrada, la vigente que dio la aptitud; la salida, la de su entrada). La columna sigue admitiendo nulo en
        // el modelo por la ranura anterior del relevo azul/verde: en la base, TR_RegistrosAcceso_Participacion la rellena en
        // todo INSERT que llegue sin ella o lo rechaza, así que ninguna fila queda sin participación.
        builder.HasOne<ParticipacionContratoAcceso>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.ParticipacionContratoAccesoId, r.ContratoAccesoId, r.EmpresaContratistaId })
            .HasPrincipalKey(p => new { p.TenantId, p.Id, p.ContratoAccesoId, p.EmpresaContratistaId })
            .HasConstraintName(FkParticipacion)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CredencialAcceso>().WithMany()
            .HasForeignKey(r => new { r.TenantId, r.CredencialId, r.TenantOrigenId, r.TrabajadorOrigenId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id, c.TenantOrigenId, c.TrabajadorOrigenId })
            .OnDelete(DeleteBehavior.Restrict);

        // Sin FK propia: TenantOrigenId y TrabajadorOrigenId son ids de procedencia del otro Tenant (los ata la FK de la
        // credencial), RegistradoPorUsuarioId vive en Identity (como en UsuarioControlAccesoCentro) y PuntoDeAccesoId espera
        // a AF-13a (shortcut en la entidad).
        // Filtro global de tenant centralizado en CaeManagerDbContext.OnModelCreating.
    }
}
