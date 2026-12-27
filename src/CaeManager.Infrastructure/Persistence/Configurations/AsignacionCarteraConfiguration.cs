using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CaeManager.Infrastructure.Persistence.Configurations;

public class AsignacionCarteraConfiguration : IEntityTypeConfiguration<AsignacionCartera>
{
    /// <summary>Como máximo una cartera principal no cerrada por Asignación de Operación.</summary>
    public const string IndicePrincipalPorOperacion = "IX_AsignacionesCartera_PrincipalPorOperacion";

    /// <summary>Solo una cartera del Tenant entero, de Gestor CAE o Coordinador CAE, puede ser la principal.</summary>
    public const string RestriccionPrincipal = "CK_AsignacionesCartera_PrincipalSoloGestorCaeTenantEntero";

    /// <summary>CHECK que solo deja «era principal al cerrarse por cascada» en una cartera cerrada (D-9).</summary>
    public const string RestriccionEraPrincipal = "CK_AsignacionesCartera_EraPrincipalSoloCerrada";

    public void Configure(EntityTypeBuilder<AsignacionCartera> builder)
    {
        builder.HasKey(a => a.Id);

        builder.Property(a => a.AsignacionOperacionId).IsRequired();
        builder.Property(a => a.PropietarioTenantId).IsRequired();
        builder.Property(a => a.OperadorTenantId).IsRequired();
        builder.Property(a => a.UsuarioId).IsRequired();
        builder.Property(a => a.Rol).HasMaxLength(AsignacionCartera.LongitudMaximaRol);
        builder.Property(a => a.VigenciaDesde).IsRequired();
        builder.Property(a => a.Estado).IsRequired().HasConversion<string>().HasMaxLength(20);
        builder.Property(a => a.MotivoCierre).HasConversion<string>().HasMaxLength(30);
        builder.Property(a => a.EsPrincipal).IsRequired().HasDefaultValue(false);
        builder.Property(a => a.EraPrincipalAlCerrarsePorCascada).IsRequired().HasDefaultValue(false);

        // "¿Qué lleva este usuario?" — la pregunta que hace el servicio de
        // alcance de datos al principio de cada circuito.
        builder.HasIndex(a => new { a.UsuarioId, a.Estado });
        // Sin índice propio por AsignacionOperacionId: la FK compuesta hacia la
        // operación ya crea uno que lo lleva de primera columna.

        // La cartera de un Gestor CAE es siempre el Tenant entero (D-7, 2026-10-02): una cartera no cerrada no
        // puede repartirse por Cliente empresarial. El CHECK es el backstop físico de la guarda de dominio
        // (AsignacionCartera) y sustituye al índice único transitorio ResponsableRelacionVigente, que existía
        // solo mientras el reparto era posible. Las carteras CERRADAS conservan su ámbito: es el histórico del
        // modo retirado (la migración ConvierteCarterasPorClienteATenantEntero las cerró con motivo Reorganizada).
        //
        // Segundo CHECK (ADR-011 § 2.7, enmienda 2026-10-08): la marca de principal solo cabe en una cartera
        // del Tenant entero cuyo rol sea Gestor CAE o Coordinador CAE (sin rol en una operación interna, donde
        // vale el de Identity). Una cartera de Consulta nunca es la principal. Backstop de
        // AsignacionCartera.DesignarPrincipal, salvo en la fecha de fin: que el principal no la tenga
        // (2026-12-25) lo impone solo el dominio, no este CHECK.
        builder.ToTable("AsignacionesCartera", t =>
        {
            t.HasCheckConstraint(
                "CK_AsignacionesCartera_TenantEnteroSalvoCerrada",
                $"\"{nameof(AsignacionCartera.AmbitoRelacionClienteId)}\" IS NULL " +
                $"OR \"{nameof(AsignacionCartera.Estado)}\" = 'Cerrada'");
            t.HasCheckConstraint(
                RestriccionPrincipal,
                $"NOT \"{nameof(AsignacionCartera.EsPrincipal)}\" OR (" +
                $"\"{nameof(AsignacionCartera.AmbitoRelacionClienteId)}\" IS NULL " +
                $"AND \"{nameof(AsignacionCartera.AmbitoCentroId)}\" IS NULL " +
                $"AND \"{nameof(AsignacionCartera.AmbitoTrabajadorId)}\" IS NULL " +
                $"AND \"{nameof(AsignacionCartera.AmbitoProyectoId)}\" IS NULL " +
                $"AND (\"{nameof(AsignacionCartera.Rol)}\" IS NULL " +
                $"OR \"{nameof(AsignacionCartera.Rol)}\" IN ('GestorCae', 'CoordinadorCae')))");
            // Tercer CHECK (D-9, 2026-10-08): «era principal al cerrarse por cascada» es histórico de una
            // cartera cerrada. En una cartera viva no significa nada, y dejarlo pasar permitiría que una
            // reactivación leyera como anterior principal a quien nunca cerró la cascada.
            t.HasCheckConstraint(
                RestriccionEraPrincipal,
                $"NOT \"{nameof(AsignacionCartera.EraPrincipalAlCerrarsePorCascada)}\" " +
                $"OR \"{nameof(AsignacionCartera.Estado)}\" = 'Cerrada'");
        });

        // Como máximo un principal vivo por Asignación de Operación. «Vivo» es no cerrado: incluye Suspendida
        // y Programada, para que reactivar o activar una cartera no produzca dos. Es la garantía real del
        // invariante: el dominio ve una cartera, no sus hermanas, y dos emisiones simultáneas solo las separa
        // este índice. No es diferible: cambiar de principal son dos guardados (apagar, encender).
        builder.HasIndex(a => a.AsignacionOperacionId, IndicePrincipalPorOperacion)
            .IsUnique()
            .HasFilter(
                $"\"{nameof(AsignacionCartera.EsPrincipal)}\" " +
                $"AND \"{nameof(AsignacionCartera.Estado)}\" <> 'Cerrada'");

        // Un usuario no puede tener dos carteras universales vigentes sobre la
        // misma operación — es el invariante que hoy impone el índice único
        // (DelegacionTenantId, UsuarioId) de AsignacionOperadorDelegado.
        builder.HasIndex(
                a => new { a.AsignacionOperacionId, a.UsuarioId },
                "IX_AsignacionesCartera_UsuarioUniversalVigente")
            .IsUnique()
            .HasFilter(
                $"\"{nameof(AsignacionCartera.Estado)}\" = 'Vigente' " +
                $"AND \"{nameof(AsignacionCartera.AmbitoRelacionClienteId)}\" IS NULL " +
                $"AND \"{nameof(AsignacionCartera.AmbitoCentroId)}\" IS NULL " +
                $"AND \"{nameof(AsignacionCartera.AmbitoTrabajadorId)}\" IS NULL " +
                $"AND \"{nameof(AsignacionCartera.AmbitoProyectoId)}\" IS NULL");

        // La FK que ata la cartera a su operación INCLUYENDO el propietario.
        // Con la clave alternativa (Id, PropietarioTenantId) de la operación,
        // una cartera cuyo propietario no sea el de su operación no se puede
        // ni escribir. Es el endurecimiento que convierte esa coherencia en
        // garantía de la base de datos y no en una comprobación de dominio.
        builder.HasOne<AsignacionOperacion>().WithMany()
            .HasForeignKey(a => new { a.AsignacionOperacionId, a.PropietarioTenantId })
            .HasPrincipalKey(o => new { o.Id, o.PropietarioTenantId })
            .OnDelete(DeleteBehavior.Restrict);

        // FKs compuestas del ámbito — mismo mecanismo y mismo motivo que en
        // AsignacionOperacion: imposibilitan físicamente apuntar a datos de
        // otro tenant.
        // F3b — AmbitoRelacionClienteId repunta contra Empresas (ver CentroConfiguration).
        builder.HasOne<Empresa>().WithMany()
            .HasForeignKey(a => new { a.PropietarioTenantId, a.AmbitoRelacionClienteId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Centro>().WithMany()
            .HasForeignKey(a => new { a.PropietarioTenantId, a.AmbitoCentroId })
            .HasPrincipalKey(c => new { c.TenantId, c.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Trabajador>().WithMany()
            .HasForeignKey(a => new { a.PropietarioTenantId, a.AmbitoTrabajadorId })
            .HasPrincipalKey(t => new { t.TenantId, t.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Proyecto>().WithMany()
            .HasForeignKey(a => new { a.PropietarioTenantId, a.AmbitoProyectoId })
            .HasPrincipalKey(p => new { p.TenantId, p.Id })
            .OnDelete(DeleteBehavior.Restrict);

        // Sin HasQueryFilter: catálogo global de autorización, igual que la
        // operación de la que cuelga.
    }
}
