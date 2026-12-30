using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorRequerimientosTec" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tec_requerimientos_perfil()</c> y no por EF: los requisitos viven en los
/// Tenants TCE y la RLS <c>aislamiento_tenant</c> los oculta, como debe, a la conexión del Tenant TEC. No pasa ningún
/// parámetro: el Tenant TEC y el usuario los toma la función del contexto firmado. Mismo patrón que
/// <see cref="LectorDocumentosInboundEnBase"/>. No deja traza (no lee Documentos ni datos personales), así que, a diferencia
/// de las lecturas X-1, puede ir dentro de una transacción.
/// </remarks>
public class LectorRequerimientosTecEnBase(CaeManagerDbContext dbContext) : ILectorRequerimientosTec
{
    public async Task<T> ConRequisitosEnInstantaneaAsync<T>(
        IConsentimientoLecturaQueryContext contexto,
        LecturaRequerimientosTec<T> lectura,
        CancellationToken cancellationToken = default)
    {
        if (!ReferenceEquals(contexto, dbContext))
            throw new InvalidOperationException("Las asignaciones y X-2 deben partir del mismo contexto.");

        // La subida espera el bloqueo en READ COMMITTED. Solo después de esa espera se toma la foto
        // de las tres lecturas, sin soltar el bloqueo ni adelantar la instantánea al inicio de la escritura.
        var independiente = dbContext.LecturaDeSubida;
        var instantanea = independiente ?? dbContext;
        var lector = independiente is null ? this : new LectorRequerimientosTecEnBase(independiente);
        return await InstantaneaDeLectura.EjecutarEstrictaAsync(instantanea, async ct =>
        {
            var requisitos = await lector.RequisitosAsync(ct);
            // X-2 devuelve el nombre del Tenant TCE. Su id procede del contrato vinculado, nunca de la asignación.
            var tenantTcePorContrato = requisitos.Count == 0
                ? new Dictionary<Guid, Guid>()
                : (await new LectorContratosVinculadosTecEnBase(instantanea).ContratosVinculadosAsync(ct))
                    .ToDictionary(c => c.ContratoAccesoId, c => c.TenantTceId);
            return await lectura(requisitos, tenantTcePorContrato, instantanea, ct);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<RequisitoTecDto>> RequisitosAsync(CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database
            // En la misma sentencia y con su instantánea: qué contratos tienen el Centro de baja.
            .SqlQuery<FilaRequisito>($"SELECT r.*, r.\"ContratoAccesoId\" IN (SELECT s.\"ContratoAccesoId\" FROM app_inbound_tec_estado_centros() s WHERE s.\"CentroEliminado\") AS \"CentroEliminado\" FROM app_inbound_tec_requerimientos_perfil() r")
            .ToListAsync(cancellationToken);

        return filas
            .Select(f => new RequisitoTecDto(
                f.ContratoAccesoId, f.TenantTceNombre, f.CentroId, f.CentroNombre, f.ClienteEmpresarialNombre, f.RequisitoId,
                f.TipoDocumentoId, f.TipoDocumentoNombre, f.Entidad, f.Criterio, f.ModoVigencia, f.VigenciaMeses, f.ToleranciaDias,
                f.BloqueaAcceso, f.AmbitoDocumento, f.CapaPlantilla, f.SePideA, f.TiposContratacion, f.ModoVigenciaAdicional,
                f.VigenciaMesesAdicional, f.NoAplicaSujetoIds ?? [], f.TiposEquivalentesNombres ?? [],
                f.TratamientoReingreso is null ? null : Enum.Parse<TratamientoRequisitosReingreso>(f.TratamientoReingreso),
                f.ReingresoEnUtc)
            {
                AsignacionPerfilId = f.AsignacionPerfilId,
                CentroEliminado = f.CentroEliminado
            })
            .ToList();
    }

    public async Task<IReadOnlySet<DocumentoParaOtroTec>> DocumentosParaOtroAsync(CancellationToken cancellationToken = default) =>
        (await dbContext.Database
            .SqlQuery<FilaParaOtro>($"SELECT * FROM app_inbound_tec_documentos_para_otro()")
            .ToListAsync(cancellationToken))
            .Select(f => new DocumentoParaOtroTec(f.ContratoAccesoId, f.DocumentoId)).ToHashSet();

    private sealed class FilaParaOtro
    {
        public Guid ContratoAccesoId { get; init; }
        public Guid DocumentoId { get; init; }
    }

    // La forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaRequisito
    {
        public Guid ContratoAccesoId { get; init; }
        public Guid? AsignacionPerfilId { get; init; }
        public string TenantTceNombre { get; init; } = string.Empty;
        public Guid CentroId { get; init; }
        public string CentroNombre { get; init; } = string.Empty;
        public string ClienteEmpresarialNombre { get; init; } = string.Empty;
        public Guid RequisitoId { get; init; }
        public Guid TipoDocumentoId { get; init; }
        public string TipoDocumentoNombre { get; init; } = string.Empty;
        public string Entidad { get; init; } = string.Empty;
        public string? Criterio { get; init; }
        public string ModoVigencia { get; init; } = string.Empty;
        public int? VigenciaMeses { get; init; }
        public int? ToleranciaDias { get; init; }
        public bool BloqueaAcceso { get; init; }
        public string AmbitoDocumento { get; init; } = string.Empty;
        public string CapaPlantilla { get; init; } = string.Empty;
        public string SePideA { get; init; } = string.Empty;
        public int TiposContratacion { get; init; }
        public string? ModoVigenciaAdicional { get; init; }
        public int? VigenciaMesesAdicional { get; init; }
        public Guid[]? NoAplicaSujetoIds { get; init; }
        public string[]? TiposEquivalentesNombres { get; init; }
        public string? TratamientoReingreso { get; init; }
        public DateTime? ReingresoEnUtc { get; init; }
        public bool CentroEliminado { get; init; }
    }
}
