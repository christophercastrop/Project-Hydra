using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorInformacionCentroTec" />
/// <remarks>
/// Por las funciones <c>SECURITY DEFINER</c> <c>app_inbound_tec_informacion_centro()</c>,
/// <c>app_inbound_tec_archivo_informacion_centro(p_version)</c> y
/// <c>app_inbound_tec_acusar_informacion_centro(p_version, p_firmante_nombre, p_firmante_cargo)</c>, y no por EF: la
/// información y sus acuses viven en el Tenant TCE y la RLS <c>aislamiento_tenant</c> los oculta, como debe, a la conexión
/// del Tenant TEC. Solo pasa la versión y el firmante, como parámetros. Mismo patrón que
/// <see cref="LectorIngresosTecEnBase"/>. Un tipo o una modalidad desconocidos lanzan en vez de leerse como otros.
/// </remarks>
public class LectorInformacionCentroTecEnBase(CaeManagerDbContext dbContext) : ILectorInformacionCentroTec, IAdministradorDelTenantPropietario
{
    // La cuenta del Operador CAE externo pertenece al Tenant de origen. La consulta corre bajo
    // la misma RLS que el acuse y solo proyecta el bloqueo de la cuenta que aún tiene el rol.
    async Task<bool> IAdministradorDelTenantPropietario.EsAdministradorEnBaseAsync(
        Guid usuarioId, Guid tenantId, CancellationToken cancellationToken)
    {
        var cuenta = await (from u in dbContext.Users.AsNoTracking()
                            join ur in dbContext.UserRoles on u.Id equals ur.UserId
                            join r in dbContext.Roles on ur.RoleId equals r.Id
                            where u.Id == usuarioId && u.TenantId == tenantId && r.Name == Roles.Administrador
                            select new { u.LockoutEnd }).SingleOrDefaultAsync(cancellationToken);
        return cuenta is not null && !ApplicationUser.BloqueoDesactivaLaCuenta(cuenta.LockoutEnd, DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<InformacionCentroTecFilaDto>> ListarAsync(CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database
            .SqlQuery<FilaInformacion>($"SELECT * FROM app_inbound_tec_informacion_centro()")
            .ToListAsync(cancellationToken);

        return filas
            .Select(f => new InformacionCentroTecFilaDto(
                f.DocumentoId, f.VersionId, f.TenantPropietarioId, f.CentroId, f.Centro, f.Nombre,
                Valor<TipoInformacionCentro>(f.Tipo), Valor<ModalidadAcuseInformacion>(f.Modalidad), f.Numero, f.PublicadaEnUtc,
                f.PlazoAcuseHasta, f.HuellaSha256, f.AcusadoEnUtc, f.FirmanteNombre, f.FirmanteCargo))
            .ToList();
    }

    public async Task<ArchivoInformacionCentroDto?> ArchivoAsync(Guid versionId, CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database
            .SqlQuery<FilaArchivo>($"SELECT * FROM app_inbound_tec_archivo_informacion_centro({versionId})")
            .ToListAsync(cancellationToken);

        return filas.Count switch
        {
            0 => null,
            1 => new ArchivoInformacionCentroDto(filas[0].TenantPropietarioId, filas[0].ArchivoUrl, filas[0].NombreArchivo, filas[0].HuellaSha256),
            _ => throw new InvalidOperationException("app_inbound_tec_archivo_informacion_centro devolvió más de un archivo para una versión."),
        };
    }

    public async Task<Result<Guid>> AcusarAsync(
        Guid versionId, string? firmanteNombre, string? firmanteCargo, CancellationToken cancellationToken = default)
    {
        try
        {
            var id = await dbContext.Database
                .SqlQuery<Guid>($"SELECT app_inbound_tec_acusar_informacion_centro({versionId}, {firmanteNombre}, {firmanteCargo}) AS \"Value\"")
                .SingleAsync(cancellationToken);
            return Result.Exito(id);
        }
        catch (PostgresException error) when (error.SqlState == "P0002")
        {
            return Result.Fallo<Guid>(InformacionCentroErrores.VersionNoEncontrada);
        }
        catch (PostgresException error) when (error.SqlState is "22023" or "22001")
        {
            // 22001 no llega con el validador del comando (los mismos topes); si llegara, es el mismo «falta o sobra firma».
            return Result.Fallo<Guid>(InformacionCentroErrores.FaltaFirmante);
        }
    }

    private static T Valor<T>(string valor) where T : struct, Enum =>
        Enum.TryParse<T>(valor, ignoreCase: false, out var resultado) && Enum.IsDefined(resultado) && !int.TryParse(valor, out _)
            ? resultado
            : throw new InvalidOperationException($"app_inbound_tec_informacion_centro devolvió un {typeof(T).Name} desconocido: {valor}.");

    // La forma de las filas que devuelven las funciones: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaInformacion
    {
        public Guid DocumentoId { get; init; }
        public Guid VersionId { get; init; }
        public Guid TenantPropietarioId { get; init; }
        public Guid CentroId { get; init; }
        public string Centro { get; init; } = string.Empty;
        public string Nombre { get; init; } = string.Empty;
        public string Tipo { get; init; } = string.Empty;
        public string Modalidad { get; init; } = string.Empty;
        public int Numero { get; init; }
        public DateTime PublicadaEnUtc { get; init; }
        public DateOnly PlazoAcuseHasta { get; init; }
        public string HuellaSha256 { get; init; } = string.Empty;
        public DateTime? AcusadoEnUtc { get; init; }
        public string? FirmanteNombre { get; init; }
        public string? FirmanteCargo { get; init; }
    }

    private sealed class FilaArchivo
    {
        public Guid TenantPropietarioId { get; init; }
        public string ArchivoUrl { get; init; } = string.Empty;
        public string NombreArchivo { get; init; } = string.Empty;
        public string HuellaSha256 { get; init; } = string.Empty;
    }
}
