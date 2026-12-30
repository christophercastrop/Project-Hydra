using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorDocumentosInbound" />
/// <remarks>
/// Por las funciones <c>SECURITY DEFINER</c> de la migración <c>AnadeLecturaInboundEntreTenants</c>: los
/// Documentos son de otro Tenant y RLS los oculta, como debe, a la conexión del Tenant lector. Solo pasa el identificador
/// del contrato y, según la operación, el del Documento. El bloqueo para el cotejo también comprueba el Tenant
/// propietario y el Trabajador esperados. El Tenant lector y el usuario se toman siempre del contexto firmado.
/// </remarks>
public sealed class LectorDocumentosInboundEnBase(CaeManagerDbContext dbContext)
    : FuncionesLecturaDocumentalInbound, ILectorDocumentosInbound, ICotejoIdentidadDocumentoInbound
{
    internal int TamanoLote { get; init; } = 4096;
    private bool ConCadenaCompleta { get; init; }

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>> DocumentosAutorizadosAsync(
        IReadOnlyCollection<Guid> contratoAccesoIds, bool conCadenaCompleta, CancellationToken cancellationToken)
    {
        ExigirFueraDeTransaccion();
        // El modo de lectura pertenece a esta operación, incluidos sus reintentos, nunca al circuito.
        var lectura = new LectorDocumentosInboundEnBase(dbContext)
        {
            TamanoLote = TamanoLote,
            ConCadenaCompleta = conCadenaCompleta
        };
        return lectura.DocumentosAutorizadosAsync(contratoAccesoIds, cancellationToken);
    }

    public async Task<AutorizacionInboundDto?> AutorizacionDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
    {
        var fila = await dbContext.Database.SqlQuery<FilaAutorizacion>($"SELECT * FROM app_inbound_autorizacion_del_contrato({contratoAccesoId})").ToListAsync(cancellationToken);

        return fila.SingleOrDefault() is { } a
            ? new AutorizacionInboundDto(a.AutorizacionId, a.VigenciaDesde, a.VigenciaHasta, a.Revocada, a.VigenteHoy, a.IncluyeDocumentosEmpresa, a.Trabajadores)
            : null;
    }

    public async Task<IReadOnlyList<DocumentoInboundDto>> DocumentosAutorizadosAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
    {
        ExigirFueraDeTransaccion();
        var filas = await dbContext.Database.SqlQuery<FilaDocumento>($"SELECT * FROM app_inbound_documentos_autorizados_v2({contratoAccesoId})").ToListAsync(cancellationToken);

        return filas
            .Select(d => new DocumentoInboundDto(
                d.DocumentoId, d.TrabajadorId, d.TrabajadorNombre, d.TrabajadorApellidos, d.TrabajadorDni, d.TipoDocumentoNombre,
                d.FechaEmision, d.FechaVencimiento, (EstadoVigenciaDocumento)d.EstadoVigencia, d.SoloConclusionAptitud,
                d.SubidoPorQuienLee, d.SubidoUtc)
            {
                AmbitoOriginal = (AmbitoDocumentoRequisito)d.AmbitoOriginal,
                EvidenciaAnteriorId = d.EvidenciaAnteriorId
            })
            .ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>> DocumentosAutorizadosAsync(
        IReadOnlyCollection<Guid> contratoAccesoIds, CancellationToken cancellationToken = default)
    {
        ExigirFueraDeTransaccion();
        cancellationToken.ThrowIfCancellationRequested();
        var ids = contratoAccesoIds.Distinct().ToArray();
        if (ids.Length == 0)
            return new Dictionary<Guid, IReadOnlyList<DocumentoInboundDto>>();

        // EF expande los identificadores al componer la función tabular. Si hacen falta varias
        // sentencias documentales, se confirman juntas antes de entregar el primer original.
        var tamanoLote = TamanoLote;
        if (ids.Length > tamanoLote && ExecutionStrategy.Current is null
            && dbContext.Database.CreateExecutionStrategy() is { RetriesOnFailure: true } estrategia)
        {
            // La estrategia instala Current durante cada intento. Se vuelve a comprobar la guarda
            // y se repite la operación completa, incluida la autorización.
            return await estrategia.ExecuteAsync<IReadOnlyCollection<Guid>, IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>>(
                ids, DocumentosAutorizadosAsync, cancellationToken);
        }

        var vigentes = new List<Guid>();
        foreach (var lote in ids.Chunk(tamanoLote))
            vigentes.AddRange(await dbContext.FromExpression(ContratosVigentes(lote)).ToArrayAsync(cancellationToken));

        var filas = new List<DocumentoPorContrato>();
        await using var transaccion = vigentes.Count > tamanoLote
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        foreach (var lote in vigentes.Chunk(tamanoLote))
            filas.AddRange(await dbContext.FromExpression(ConCadenaCompleta ? OriginalesConCadena(lote) : Originales(lote))
                .ToListAsync(cancellationToken));
        if (transaccion is not null)
            await transaccion.CommitAsync(cancellationToken);

        return filas.GroupBy(f => f.ContratoAccesoId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<DocumentoInboundDto>)g.Select(f => f.Documento).ToList());
    }

    public async Task<ArchivoInboundDto?> ArchivoAutorizadoAsync(Guid contratoAccesoId, Guid documentoId, CancellationToken cancellationToken = default)
    {
        ExigirFueraDeTransaccion();
        var fila = await dbContext.Database.SqlQuery<FilaArchivo>($"SELECT * FROM app_inbound_archivo_autorizado({contratoAccesoId}, {documentoId})").ToListAsync(cancellationToken);

        return fila.SingleOrDefault() is { } a
            ? new ArchivoInboundDto(a.DocumentoId, a.TenantPropietarioId, a.ArchivoUrl, a.SoloConclusionAptitud)
            : null;
    }

    public async Task<(ArchivoInboundDto Archivo, LecturaOficialSombra? Lectura)?> AperturaSombraAsync(
        Guid contratoAccesoId, Guid documentoId, CancellationToken cancellationToken = default)
    {
        ExigirFueraDeTransaccion();
        var fila = await dbContext.Database.SqlQuery<FilaSombra>($"SELECT * FROM public.app_inbound_apertura_sombra({contratoAccesoId}, {documentoId})").ToListAsync(cancellationToken);
        if (fila.SingleOrDefault() is not { } a)
            return null;

        var archivo = new ArchivoInboundDto(a.DocumentoId, a.TenantPropietarioId, a.ArchivoUrl, a.SoloConclusionAptitud);
        LecturaOficialSombra? lectura = null;
        if (a.Huella is { } huella && a.AnalizadaEnUtc is { } fecha
            && Enum.TryParse<PerfilDocumentoOficial>(a.Perfil, out var perfil) && perfil.ToString() == a.Perfil
            && Enum.TryParse<NivelConfianzaDocumental>(a.Confianza, out var confianza) && Enum.IsDefined(confianza)
            && confianza.ToString() == a.Confianza
            && Enum.TryParse<ResultadoCotejoDocumentoOficial>(a.Cotejo, out var cotejo) && Enum.IsDefined(cotejo)
            && cotejo.ToString() == a.Cotejo)
            lectura = new(a.TenantPropietarioId, a.DocumentoId, huella, perfil, fecha, confianza, cotejo, a.Emision, a.Periodo);
        return (archivo, lectura);
    }

    async Task<bool> ICotejoIdentidadDocumentoInbound.CoincideIdentidadBajoBloqueoAsync(
        CaeManagerDbContext contextoVeredicto, Guid tenantOrigen, Guid contratoId, Guid documentoId,
        Guid trabajadorId, NumeroIdentidadVisto vista, CancellationToken dentro)
    {
        if (dbContext != contextoVeredicto || dbContext.Database.CurrentTransaction is null
            || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("El cotejo de identidad exige la transacción propia del veredicto.");

        // El FOR SHARE exige la misma lectura que la cola. La vigencia laboral solo rige el acceso al Centro.
        var bloqueado = await BloqueoDelOriginal(dbContext.ContratosAcceso, tenantOrigen, contratoId, documentoId, trabajadorId)
            .SingleOrDefaultAsync(dentro);
        if (!bloqueado)
            return false;

        // El listado autorizado previo ya confirmó su traza en autocommit. Esta comprobación
        // interna solo devuelve un sí o un no, sin entregar otro listado ni enviar el número
        // visto a SQL. Otra sentencia tras la espera ve el cambio confirmado con READ COMMITTED.
        var numeros = await NumeroDelOriginal(dbContext.ContratosAcceso, contratoId, documentoId, trabajadorId)
            .ToListAsync(dentro);
        return numeros.Count == 1 && vista.CoincideCon(numeros[0]);
    }

    // La traza de AccesosLecturaInbound la inserta la propia función en la sentencia que da la lectura. Dentro de una
    // transacción del llamante, su rollback la borraría y quedaría una lectura sin registro: se rechaza antes de llamar,
    // tanto la transacción de EF como una ambiental (System.Transactions), en la que Npgsql se alista solo.
    private void ExigirFueraDeTransaccion()
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "La lectura Inbound entre Tenants deja su traza en AccesosLecturaInbound y no puede ir dentro de una " +
                "transacción: un rollback del llamante borraría la traza de una lectura que sí se dio. Llámala fuera de la transacción.");
    }

    // Formas de las filas que devuelven las funciones: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaAutorizacion
    {
        public Guid AutorizacionId { get; init; }
        public DateOnly VigenciaDesde { get; init; }
        public DateOnly? VigenciaHasta { get; init; }
        public bool Revocada { get; init; }
        public bool VigenteHoy { get; init; }
        public bool IncluyeDocumentosEmpresa { get; init; }
        public int Trabajadores { get; init; }
    }

    private sealed class FilaDocumento
    {
        public Guid DocumentoId { get; init; }
        public Guid? TrabajadorId { get; init; }
        public string? TrabajadorNombre { get; init; }
        public string? TrabajadorApellidos { get; init; }
        public string? TrabajadorDni { get; init; }
        public string TipoDocumentoNombre { get; init; } = string.Empty;
        public DateOnly FechaEmision { get; init; }
        public DateOnly? FechaVencimiento { get; init; }
        public int EstadoVigencia { get; init; }
        public bool SoloConclusionAptitud { get; init; }

        // D-12: la función compara los dos autores de la versión con el usuario del contexto firmado
        // (migración MarcaInboundSubidoPorQuienLee); ningún identificador de usuario del Tenant propietario sale de ella.
        public bool SubidoPorQuienLee { get; init; }
        public DateTime SubidoUtc { get; init; }
        public int AmbitoOriginal { get; init; }
        public Guid? EvidenciaAnteriorId { get; init; }
    }

    private sealed class FilaSombra : FilaArchivo
    {
        public string? Huella { get; init; }
        public string? Perfil { get; init; }
        public DateTime? AnalizadaEnUtc { get; init; }
        public string? Confianza { get; init; }
        public string? Cotejo { get; init; }
        public DateOnly? Emision { get; init; }
        public string? Periodo { get; init; }
    }

    private class FilaArchivo
    {
        public Guid DocumentoId { get; init; }
        public Guid TenantPropietarioId { get; init; }
        public string? ArchivoUrl { get; init; }
        public bool SoloConclusionAptitud { get; init; }
    }
}
