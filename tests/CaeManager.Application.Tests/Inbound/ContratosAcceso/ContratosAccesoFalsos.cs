using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>Un contrato sin evidencias ni veredictos.</summary>
internal sealed class SinDecisionesInboundFalso : IEvidenciasInboundQueryContext, IVeredictosInboundQueryContext
{
    public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(Array.Empty<EvidenciaInbound>().AsQueryable());
    public IQueryable<VeredictoInbound> VeredictosInbound => new TestAsyncQueryable<VeredictoInbound>(Array.Empty<VeredictoInbound>().AsQueryable());
}

public class ContratoAccesoRepositorioFalso : IContratoAccesoRepository
{
    public Task BloquearVigenciaDelCentroAsync(Guid centroId, CancellationToken ct) => Task.CompletedTask;

    public List<ContratoAcceso> Contratos { get; } = [];

    public Task<ContratoAcceso?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(Contratos.FirstOrDefault(c => c.Id == id && !c.EstaEliminado));

    public Task<ContratoAcceso?> ReleerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        ObtenerPorIdAsync(id, cancellationToken);

    public Task<ContratoAcceso?> ReleerConParticipacionesPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        ObtenerConParticipacionesPorIdAsync(id, cancellationToken);

    /// <summary>Contratos leídos con <see cref="ObtenerBloqueandoCierreAsync"/>, en orden.</summary>
    public List<Guid> Bloqueados { get; } = [];

    public HashSet<(Guid Contrato, Guid Trabajador)> Asignados { get; } = [];

    public Guid AsignarTrabajador(Guid contratoId)
    {
        var trabajador = Guid.NewGuid();
        Asignados.Add((contratoId, trabajador));
        return trabajador;
    }

    public Task<bool> ComprobarAsignacionBloqueandoRetiradaAsync(
        Guid contratoId, Guid trabajadorId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Asignados.Contains((contratoId, trabajadorId)));

    /// <summary>
    /// Un cierre que confirma mientras el escritor espera el bloqueo. Como la base tras la espera, el fake devuelve una copia
    /// nueva con el cierre aplicado y la pone en <see cref="Contratos"/>: una referencia obtenida antes con
    /// <see cref="ObtenerPorIdAsync"/> sigue viendo el contrato abierto, como la instancia vieja que EF habría soltado.
    /// </summary>
    public Action<ContratoAcceso>? CierreMientrasEspera { get; set; }

    private static readonly System.Reflection.MethodInfo CopiaSuperficial =
        typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    public async Task<ContratoAcceso?> ObtenerBloqueandoCierreAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Bloqueados.Add(id);
        var contrato = await ObtenerPorIdAsync(id, cancellationToken);
        if (contrato is null || CierreMientrasEspera is not { } cierre)
            return contrato;

        CierreMientrasEspera = null; // un cierre ocurre una vez
        var cerrado = (ContratoAcceso)CopiaSuperficial.Invoke(contrato, null)!;
        cierre(cerrado);
        Contratos[Contratos.IndexOf(contrato)] = cerrado;
        return cerrado;
    }

    public Task<ContratoAcceso?> ObtenerConParticipacionesPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        ObtenerPorIdAsync(id, cancellationToken);

    public Task<IReadOnlyList<ContratoAcceso>> ReleerAbiertosDelGeneralAsync(
        Guid contratoGeneralId, Guid? excepto = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ContratoAcceso>>([.. Contratos.Where(c => c.ContratoGeneralId == contratoGeneralId
            && c.Id != excepto && !c.EstaEliminado && c.FechaCierreReal is null && c.Estado is EstadoContratoAcceso.PendienteDeConfirmar
                or EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido)]);

    public void Agregar(ContratoAcceso contrato) => Contratos.Add(contrato);
}

public class ContratosAccesoQueryContextFalso : IContratosAccesoQueryContext
{
    public List<(Guid Contrato, Guid Participacion)> RecuentosRetirada { get; } = [];
    public Task<EfectoRetiradaParticipacionDto?> ContarEfectoRetiradaAsync(
        ContratoAcceso contrato, Guid participacionId, CancellationToken cancellationToken)
    {
        RecuentosRetirada.Add((contrato.Id, participacionId));
        return Task.FromResult<EfectoRetiradaParticipacionDto?>(new(1, 1));
    }

    public bool HayTransaccionAbierta { get; set; }
    public List<ContratoAcceso> ListaContratos { get; } = [];
    public List<AsignacionTrabajadorContratoAcceso> AsignacionesIndividuales { get; } = [];
    public Action<Guid>? AlLeerAsignaciones { get; set; }
    public List<Guid> TenantsTecConsultados { get; } = [];
    public List<Guid[]> OrigenesPorLote { get; } = [];

    private int _profundidadInstantanea;

    /// <summary>Cuántas veces se abrió una instantánea de lectura (<see cref="EnInstantaneaDeLecturaAsync{T}"/>).</summary>
    public int InstantaneasAbiertas { get; private set; }

    /// <summary>
    /// Lecturas de asignaciones confirmadas o de contratos hechas fuera de una instantánea. El doble no reproduce el
    /// aislamiento de PostgreSQL: solo deja comprobar que quien necesita una foto coherente lee dentro de una.
    /// </summary>
    public int LecturasFueraDeInstantanea { get; private set; }

    public Dictionary<(Guid TenantTec, Guid Trabajador), string> DocumentosActuales { get; } = [];

    /// <summary>
    /// Trabajadores cuya ficha se borró en el Tenant de la Empresa contratista. Como en PostgreSQL, la lectura sin cotejo los
    /// omite, y la que coteja la identidad solo los devuelve, para reemitir, si tienen la credencial emitida y una evidencia
    /// Aceptada en ese contrato.
    /// </summary>
    public HashSet<(Guid TenantTec, Guid Trabajador)> FichasBorradas { get; } = [];

    /// <summary>Contratos cuya Empresa contratista se dio de baja antes de hoy: sus asignaciones ocupan cupo y no dan acceso.</summary>
    public HashSet<Guid> ContratosConEmpresaDeBaja { get; } = [];
    public IReadOnlyList<CredencialAcceso> Credenciales { get; set; } = [];
    public IReadOnlyList<EvidenciaInbound> Evidencias { get; set; } = [];
    public List<Guid> EvidenciasCotejadasAlGuardar { get; } = [];
    public List<Guid?> CentrosDelCotejo { get; } = [];

    public async Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarConfirmadasPorLoteAsync(
        IReadOnlyList<FiltroAsignacionesConfirmadas> filtros, CancellationToken cancellationToken,
        bool cotejarIdentidad = false, bool conEmpresaDeBaja = false)
    {
        OrigenesPorLote.Add(filtros.Select(f => f.TenantTecId).ToArray());
        var resultado = new List<AsignacionIndividualConfirmada>();
        foreach (var filtro in filtros)
        {
            var filas = await ListarAsignacionesConfirmadasAsync(filtro.TenantTecId, filtro.CentroId, filtro.TrabajadorId,
                cancellationToken, cotejarIdentidad, contratosVisibles: filtro.ContratosVisibles, conEmpresaDeBaja: conEmpresaDeBaja);
            resultado.AddRange(filas.Select(a => a with { TenantTecDelLote = filtro.TenantTecId }));
        }
        return resultado;
    }

    public Task<IReadOnlyList<AsignacionIndividualConfirmada>> ListarAsignacionesConfirmadasAsync(
        Guid tenantTecId, Guid? centroId, Guid? trabajadorId, CancellationToken cancellationToken,
        bool cotejarIdentidad = false, Guid? evidenciaParaEmitir = null, Guid[]? contratosVisibles = null, bool conEmpresaDeBaja = false)
    {
        if (evidenciaParaEmitir is { } id)
            EvidenciasCotejadasAlGuardar.Add(id);
        else
            AnotarLectura();
        AlLeerAsignaciones?.Invoke(tenantTecId);
        if (cotejarIdentidad)
            CentrosDelCotejo.Add(centroId);
        TenantsTecConsultados.Add(tenantTecId);
        return Task.FromResult<IReadOnlyList<AsignacionIndividualConfirmada>>(AsignacionesIndividuales
            .Where(a => contratosVisibles is null || contratosVisibles.Contains(a.ContratoAccesoId))
            .Where(a => conEmpresaDeBaja || !ContratosConEmpresaDeBaja.Contains(a.ContratoAccesoId))
            .Where(a => a.TenantId == tenantTecId && a.EstaVigente && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada
                && (centroId is null || a.CentroId == centroId) && (trabajadorId is null || a.TrabajadorId == trabajadorId))
            .Select(a =>
            {
                var fila = new AsignacionIndividualConfirmada(a.TrabajadorId, a.ContratoAccesoId, a.CentroId);
                if (FichasBorradas.Contains((tenantTecId, a.TrabajadorId)))
                    return cotejarIdentidad && evidenciaParaEmitir is null
                        && Credenciales.Any(c => c.TenantOrigenId == tenantTecId && c.TrabajadorOrigenId == a.TrabajadorId
                            && c.Estado == EstadoCredencialAcceso.Emitida && !c.EstaEliminado)
                        && Evidencias.Any(e => e.TenantOrigenId == tenantTecId && e.TrabajadorOrigenId == a.TrabajadorId
                            && e.ContratoAccesoId == a.ContratoAccesoId && e.Estado == EstadoEvidenciaInbound.Aceptada && !e.EstaEliminado)
                            ? fila with { RequiereReemision = true, FaltaValidarDocumento = true }
                            : null;
                if (!cotejarIdentidad && evidenciaParaEmitir is null)
                    return fila;

                var hayFicha = DocumentosActuales.TryGetValue((tenantTecId, a.TrabajadorId), out var documento);
                var actual = ValidadorIdentificacion.Normalizar(documento);
                bool Coincide(string? valor) => actual is not null && ValidadorIdentificacion.Normalizar(valor) == actual;
                var emitida = Credenciales.SingleOrDefault(c => c.TenantOrigenId == tenantTecId && c.TrabajadorOrigenId == a.TrabajadorId
                    && c.Estado == EstadoCredencialAcceso.Emitida && !c.EstaEliminado);
                var evidencia = Evidencias.Where(e => e.TenantOrigenId == tenantTecId && e.TrabajadorOrigenId == a.TrabajadorId
                        && e.ContratoAccesoId == a.ContratoAccesoId && e.Estado == EstadoEvidenciaInbound.Aceptada && !e.EstaEliminado
                        && (evidenciaParaEmitir is null ? Coincide(e.SujetoDocumentoIdentidad) : e.Id == evidenciaParaEmitir))
                    .OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id).FirstOrDefault();
                if (evidenciaParaEmitir.HasValue && (!hayFicha || evidencia is null))
                    return null;

                return fila with
                {
                    RequiereReemision = emitida is not null && !Coincide(emitida.SujetoDocumentoIdentidad),
                    FaltaValidarDocumento = !Coincide(evidencia?.SujetoDocumentoIdentidad)
                };
            }).OfType<AsignacionIndividualConfirmada>().ToList());
    }

    /// <summary>
    /// Si se fija, la próxima instantánea exterior (no anidada) simula un reintento de la estrategia de ejecución: ejecuta la
    /// lectura una vez, descarta su resultado como si el intento hubiera fallado de forma transitoria, llama a esta acción (lo
    /// que otra operación confirma entre los dos intentos) y vuelve a ejecutar la lectura. Se consume en ese uso. Las
    /// anidadas corren dentro de la transacción de fuera y no reintentan por su cuenta, como en <c>InstantaneaDeLectura</c>.
    /// </summary>
    public Action? EntreIntentos { get; set; }

    public async Task<T> EnInstantaneaDeLecturaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken cancellationToken = default)
    {
        InstantaneasAbiertas++;
        var reintento = _profundidadInstantanea == 0 ? EntreIntentos : null;
        if (reintento is not null)
            EntreIntentos = null;
        _profundidadInstantanea++;
        try
        {
            if (reintento is not null)
            {
                await lectura(cancellationToken);
                reintento();
            }

            return await lectura(cancellationToken);
        }
        finally
        {
            _profundidadInstantanea--;
        }
    }

    public bool DentroDeInstantanea => _profundidadInstantanea > 0;

    /// <summary>
    /// Anota una lectura de este contexto o de otro que comparte el mismo <c>DbContext</c> (el doble de evidencias de los
    /// tests de la credencial) para contar las que quedan fuera de una instantánea.
    /// </summary>
    public void AnotarLectura()
    {
        if (_profundidadInstantanea == 0)
            LecturasFueraDeInstantanea++;
    }

    public AsignacionTrabajadorContratoAcceso SembrarAsignacion(
        ContratoAcceso contrato, Guid tenantTecId, Guid trabajadorId,
        EstadoAsignacionTrabajadorContrato estado = EstadoAsignacionTrabajadorContrato.Confirmada, Guid? centroId = null)
    {
        var centro = centroId ?? contrato.CentroId;
        var existente = AsignacionesIndividuales.SingleOrDefault(a => a.EstaVigente && a.ContratoAccesoId == contrato.Id
            && a.CentroId == centro && a.TenantId == tenantTecId && a.TrabajadorId == trabajadorId);
        if (existente is not null)
            return existente;

        var asignacion = TenantDeEntidad.Fijar(AsignacionTrabajadorContratoAcceso.Asignar(
            Guid.NewGuid(), contrato.Id, centro, trabajadorId, Guid.NewGuid(), DateTime.UnixEpoch), tenantTecId);
        typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.Estado))!.SetValue(asignacion, estado);
        AsignacionesIndividuales.Add(asignacion);
        return asignacion;
    }

    // El filtro global de soft delete lo pone el DbContext real; el doble lo reproduce para que las consultas se
    // prueben contra lo mismo que verían.
    public IQueryable<ContratoAcceso> ContratosAcceso
    {
        get
        {
            AnotarLectura();
            return new TestAsyncQueryable<ContratoAcceso>(ListaContratos.Where(c => !c.EstaEliminado).AsQueryable());
        }
    }

    /// <summary>Centros dados de baja (A-4). Los demás Centros de los contratos sembrados están vigentes.</summary>
    public HashSet<Guid> CentrosDeBaja { get; } = [];

    public IQueryable<Guid> CentrosVigentes
    {
        get
        {
            AnotarLectura();
            return new TestAsyncQueryable<Guid>(ListaContratos.Select(c => c.CentroId).Distinct()
                .Where(id => !CentrosDeBaja.Contains(id)).ToList().AsQueryable());
        }
    }

    public List<ActividadContrato> ListaActividades { get; } = [];

    public List<RiesgoContrato> ListaRiesgos { get; } = [];

    public IQueryable<ActividadContrato> ActividadesContrato => new TestAsyncQueryable<ActividadContrato>(ListaActividades.AsQueryable());

    public IQueryable<RiesgoContrato> RiesgosContrato => new TestAsyncQueryable<RiesgoContrato>(ListaRiesgos.AsQueryable());
}

public sealed class PoliticaNotaInternaFalsa(bool puedeLeer) : IPoliticaNotaInterna
{
    public Task<bool> PuedeLeerAsync(CancellationToken cancellationToken = default) => Task.FromResult(puedeLeer);

    public Task<bool> TieneAccesoTotalAlTenantAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>
/// Una cartera acotada (sin acceso total ni el Tenant entero) cuyas listas de Clientes empresariales, Empresas y Subcontratas
/// visibles vienen <c>null</c>: lo que <c>AlcanceEmpresasContratistas</c> tiene que tratar como vacío (falla cerrado).
/// </summary>
public sealed class CarteraAcotadaConListasNull()
    : CaeManager.Application.Tests.Clientes.AlcanceDatosServiceFalso(tieneAccesoTotal: false), IAlcanceDatosService
{
    public new Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    public new Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    public new Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    public new Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);
}

public static class TenantDeEntidad
{
    /// <summary>Lo que estampa el interceptor de sellado al guardar: el doble no lo hace.</summary>
    public static T Fijar<T>(T entidad, Guid tenantId) where T : EntidadConTenant
    {
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenantId);
        return entidad;
    }
}
