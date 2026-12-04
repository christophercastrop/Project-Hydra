using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.EstadoMaterializado;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Alertas.Queries.ObtenerAlertas;

/// <summary>
/// Se calcula en vivo sobre Documentos en cada petición, en vez de leer de
/// una tabla propia sincronizada por un job en segundo plano — una vista
/// calculada nunca puede desincronizarse del estado real (ver Project-Hydra-Negocio/tecnico/ROADMAP.md).
/// Excepción desde la PR 9 del estado materializado: los documentos «faltantes» (un Tipo exigido sin ningún Documento) se leen
/// de los pares de <c>EstadosRequisito</c> cuando el Tenant está completo y las filas son fiables
/// (<see cref="ILectorEstadoRequisitos"/>, con el alcance de quien mira aplicado al leer), y se calculan como siempre en cualquier
/// otro caso, que sigue siendo la referencia; los vencimientos de documentos se calculan siempre en vivo.
/// El agregado de dominio y la tabla Alertas que existieron para esto se
/// retiraron (REC-069/DEC-23): nadie los producía ni los consumía, y la
/// notificación real ya va por <c>NotificacionUsuario</c> y correo. <c>EnvioAlertasVencimientoHostedService</c>
/// (Infrastructure, Issue #2) sí llama a esto periódicamente para el resumen
/// por correo, pero sigue siendo cálculo en vivo en cada ejecución — no una
/// tabla propia. Cubre los vencimientos de documentos de Trabajador y de Empresa.
/// Las alertas de Empresa conservan ese sujeto, sin atribuirlas a un Trabajador ni a un Centro.
///
/// P1-15 de Project-Hydra-Negocio/MATURITY_REVIEW.md añade el segundo bloque:
/// "documento faltante" — un Trabajador con Asignación activa a un Centro
/// que exige (vía TipoDocumentoCentro, o globalmente si un TipoDocumento no
/// tiene ninguna fila ahí — ver ese comentario) un TipoDocumento marcado
/// EsObligatorio, y ningún Documento de ese tipo para ese Trabajador. Antes
/// de esto, un requisito sin ningún Documento no aparecía en ningún sitio:
/// no es "Vencido" (no hay fila que evaluar) ni "SinCaducidad" (ese estado es
/// para Documentos existentes sin vigencia) — el hueco funcional exacto que
/// señala el informe de madurez.
/// </summary>
[AreaDelEncargo("Alertas")]
public record ObtenerAlertasQuery : IRequest<IReadOnlyList<AlertaDto>>;

/// <param name="CentroId">
/// Solo resuelto para alertas de "documento faltante" (exacto, viene del par
/// Trabajador-Centro evaluado) y para alertas de vigencia vía el Centro
/// "principal" del Trabajador (<see cref="IResolverClientePrincipalService"/>)
/// — null si el Trabajador no tiene ninguna asignación activa.
/// </param>
/// <param name="ClienteId">
/// Cliente del <see cref="CentroId"/> resuelto — alimenta la agrupación "por
/// situación" del rediseño de Inicio (hallazgo P-03 de la auditoría de
/// producto 2026-08-16). Ver el comentario de <see cref="IResolverClientePrincipalService"/>
/// sobre por qué una alerta de vigencia (sin Centro propio) no tiene un
/// Cliente canónico cuando el Trabajador tiene varias asignaciones activas.
/// </param>
public record AlertaDto(
    Guid? DocumentoId,
    Guid? TrabajadorId,
    string TrabajadorNombre,
    Guid TipoDocumentoId,
    string TipoDocumentoNombre,
    DateOnly? FechaVencimiento,
    EstadoDocumento Estado,
    string? ArchivoUrl,
    string? CentroNombre,
    Guid? CentroId = null,
    Guid? ClienteId = null,
    string? ClienteNombre = null,
    Guid? EmpresaId = null,
    string? EmpresaNombre = null)
{
    public string PropietarioNombre => TrabajadorId is null ? EmpresaNombre ?? string.Empty : TrabajadorNombre;

    /// <summary>
    /// Identidad de la fila que una pantalla pinta para esta alerta. Es la clave <c>@key</c> de la
    /// fila y la identidad del detalle abierto, así que tiene que ser única entre filas hermanas.
    /// Una alerta con documento es ese documento. Una alerta sin documento (Faltante) es el par
    /// Trabajador-Centro-Tipo de documento: el mismo Trabajador asignado a dos Centros a los que
    /// les falta el mismo Tipo de documento da dos alertas, y con solo Trabajador-Tipo las dos
    /// compartían Id (claves duplicadas: el renderizador de Blazor lanza «Attempting to return
    /// wrong pooled instance» y el circuito muere, medido en la landing del Coordinador CAE).
    /// </summary>
    public string IdDeFila(string prefijo) => IdDeFilaDeCola.Alerta(prefijo, DocumentoId, TrabajadorId, TipoDocumentoId, CentroId);
}

public class ObtenerAlertasQueryHandler(
    IConfiguracionQueryContext configuracionContext,
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IAsignacionesQueryContext asignacionesContext,
    ICentrosQueryContext centrosContext,
    IEmpresasQueryContext empresasContext,
    IResolverClientePrincipalService resolverClientePrincipal,
    IAlcanceDatosService alcanceDatos,
    IDocumentosFaltantesService documentosFaltantesService,
    IProyectosQueryContext proyectosContext,
    IRequisitosEventoQueryContext requisitosEventoContext,
    ILectorEstadoRequisitos? lectorRequisitos = null,
    MemoParametrosSistema? memoParametros = null)
    : IRequestHandler<ObtenerAlertasQuery, IReadOnlyList<AlertaDto>>
{
    // Sin lector (quien construye el manejador a mano: el resumen diario por correo, los tests), todo se calcula como siempre.
    private readonly ILectorEstadoRequisitos lector = lectorRequisitos ?? SinLectorDeEstadoRequisitos.Instancia;

    public async Task<IReadOnlyList<AlertaDto>> Handle(ObtenerAlertasQuery request, CancellationToken cancellationToken)
    {
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        var empresaIdsVisibles = await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);

        return await CalcularAsync(trabajadorIdsVisibles, centroIdsVisibles, empresaIdsVisibles, cancellationToken);
    }

    /// <summary>
    /// Punto de entrada explícito (sin pasar por MediatR ni por
    /// <see cref="IAlcanceDatosService"/>, que depende del usuario de la
    /// sesión actual y no existe fuera de una petición HTTP/circuito) para
    /// quien ya sabe qué alcance quiere aplicar — <c>null</c> en cualquiera
    /// de los dos significa "sin restricción". Usado por
    /// <c>EnvioAlertasVencimientoHostedService</c> (Infrastructure) para un
    /// resumen diario por correo sin cartera, dentro de un
    /// <c>AmbitoTenantExplicito</c> ya establecido por tenant.
    /// </summary>
    public async Task<IReadOnlyList<AlertaDto>> CalcularAsync(
        IReadOnlyList<Guid>? trabajadorIdsVisibles, IReadOnlyList<Guid>? centroIdsVisibles,
        IReadOnlyList<Guid>? empresaIdsVisibles, CancellationToken cancellationToken)
    {
        var parametros = await configuracionContext.LeerParametrosSistemaAsync(memoParametros, cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        // Un documento con vencimiento más allá del umbral ámbar es SIEMPRE
        // Vigente (ver CalculadoraEstadoDocumento) y el filtro de más abajo lo
        // descarta igual — pero antes se traía de PostgreSQL primero y se
        // descartaba en memoria. Este límite superior acota la consulta al
        // universo que puede alertar (Vencido no tiene límite inferior: un
        // documento caducado hace años debe seguir alertando, por eso el
        // filtro es solo por arriba).
        var fechaLimiteAlerta = DocumentosConAlertaDeVigencia.FechaLimite(hoy, parametros);

        // Un voluntario inactivo, sin evento vigente ni futuro, no se borra; pero sus vencimientos no avisan.
        var voluntariosInactivos = ActividadVoluntarios.VoluntariosInactivosIds(trabajadoresContext.Trabajadores, proyectosContext, hoy);

        var vigenciaFilas = await (
            from documento in DocumentosConAlertaDeVigencia.DeTrabajador(
                documentosContext, trabajadoresContext, tiposDocumentoContext, proyectosContext, trabajadorIdsVisibles, hoy)
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            // El nombre de la Empresa del Trabajador en la misma consulta (la misma lectura de Empresas, bajo RLS, que hacía
            // la búsqueda por lote del final): sin fila visible, ninguno, como allí.
            join empresa in empresasContext.Empresas on trabajador.EmpresaId equals (Guid?)empresa.Id into empresasDelTrabajador
            from empresa in empresasDelTrabajador.DefaultIfEmpty()
            where documento.FechaVencimiento != null && documento.FechaVencimiento <= fechaLimiteAlerta
            // Sin orden propio, dos alertas con la misma gravedad y fecha salían en el orden que eligiera el plan de PostgreSQL
            // (el join de arriba puede cambiarlo). El Id solo cierra ese empate: el orden visible sigue siendo el de abajo.
            orderby documento.Id
            select new
            {
                DocumentoId = documento.Id,
                TrabajadorId = trabajador.Id,
                TrabajadorNombre = trabajador.Nombre + " " + trabajador.Apellidos,
                TipoDocumentoId = tipoDocumento.Id,
                TipoDocumentoNombre = tipoDocumento.Nombre,
                documento.FechaVencimiento,
                documento.ArchivoUrl,
                trabajador.EmpresaId,
                EmpresaNombre = empresa == null ? null : empresa.RazonSocial
            })
            .ToListAsync(cancellationToken);

        var alertasVigenciaSinCliente = vigenciaFilas
            .Select(f => new AlertaDto(
                f.DocumentoId, f.TrabajadorId, f.TrabajadorNombre, f.TipoDocumentoId, f.TipoDocumentoNombre,
                f.FechaVencimiento,
                // El where solo deja filas con fecha, que por
                // CK_Documentos_EstadoVigenciaCoherente son siempre VenceEnFecha.
                CalculadoraEstadoDocumento.Calcular(
                    VigenciaDocumento.VenceEl(f.FechaVencimiento!.Value), hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias),
                f.ArchivoUrl, CentroNombre: null, EmpresaId: f.EmpresaId))
            .Where(a => a.Estado is EstadoDocumento.Proximo or EstadoDocumento.Urgente or EstadoDocumento.Vencido)
            .ToList();

        var clientePrincipalPorTrabajador = await resolverClientePrincipal.ResolverPorTrabajadorAsync(
            alertasVigenciaSinCliente.Select(a => a.TrabajadorId!.Value).Distinct().ToList(), cancellationToken);

        var alertasVigencia = alertasVigenciaSinCliente.Select(a =>
            clientePrincipalPorTrabajador.TryGetValue(a.TrabajadorId!.Value, out var principal)
                ? a with { CentroId = principal.CentroId, ClienteId = principal.ClienteId, ClienteNombre = principal.ClienteNombre }
                : a);

        var alertasFaltantes = await ObtenerFaltantesAsync(
            trabajadorIdsVisibles, centroIdsVisibles, voluntariosInactivos, hoy, cancellationToken);

        // La vigencia de un documento de Empresa no depende de que tenga personas asignadas a un Centro.
        // Se conserva como sujeto la Empresa; no se inventa un Trabajador ni un Cliente empresarial principal.
        var documentosEmpresa = await (
            from documento in DocumentosConAlertaDeVigencia.DeEmpresa(documentosContext, empresasContext, tiposDocumentoContext, empresaIdsVisibles, fechaLimiteAlerta)
            join empresa in empresasContext.Empresas on documento.EmpresaId!.Value equals empresa.Id
            join tipo in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipo.Id
            select new
            {
                documento.Id,
                documento.EmpresaId,
                empresa.RazonSocial,
                TipoId = tipo.Id,
                tipo.Nombre,
                documento.FechaVencimiento,
                documento.ArchivoUrl
            })
            .ToListAsync(cancellationToken);
        var alertasEmpresa = documentosEmpresa.Select(d => new AlertaDto(
            d.Id, null, string.Empty, d.TipoId, d.Nombre, d.FechaVencimiento,
            CalculadoraEstadoDocumento.Calcular(VigenciaDocumento.VenceEl(d.FechaVencimiento!.Value),
                hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias),
            d.ArchivoUrl, CentroNombre: null, EmpresaId: d.EmpresaId, EmpresaNombre: d.RazonSocial));

        var combinadas = alertasVigencia
            .Concat(alertasFaltantes)
            .Concat(alertasEmpresa)
            .OrderBy(a => SeveridadEstadoDocumento.Rango(a.Estado))
            .ThenBy(a => a.FechaVencimiento)
            .ToList();

        // Lo que ya se leyó de Empresas en las dos consultas de vigencia: con fila (su nombre) o sin fila visible (null).
        var nombresLeidos = new Dictionary<Guid, string?>();
        foreach (var fila in vigenciaFilas.Where(f => f.EmpresaId is not null))
            nombresLeidos.TryAdd(fila.EmpresaId!.Value, fila.EmpresaNombre);
        foreach (var documento in documentosEmpresa.Where(d => d.EmpresaId is not null))
            nombresLeidos[documento.EmpresaId!.Value] = documento.RazonSocial;

        return await ConEmpresaNombreAsync(combinadas, nombresLeidos, cancellationToken);
    }

    /// <summary>
    /// Nombre de Empresa resuelto en un único lote al final (no por fila):
    /// alimenta la agrupación Empresa→Trabajador de "Requiere atención" en
    /// vocabulario Consultora (GrupoCola, ver también
    /// ObtenerDocumentacionBloqueantePendienteQuery, mismo patrón). Solo se consulta
    /// Empresas por las que no vinieron ya en las consultas de vigencia (las de los documentos
    /// faltantes): si no queda ninguna, no hay ida a la base de datos.
    /// </summary>
    private async Task<List<AlertaDto>> ConEmpresaNombreAsync(
        List<AlertaDto> alertas, Dictionary<Guid, string?> nombresLeidos, CancellationToken cancellationToken)
    {
        var empresaIds = alertas.Where(a => a.EmpresaId is not null).Select(a => a.EmpresaId!.Value).Distinct().ToList();
        if (empresaIds.Count == 0) return alertas;

        var porLeer = empresaIds.Where(id => !nombresLeidos.ContainsKey(id)).ToList();
        var nombresPorEmpresa = nombresLeidos
            .Where(par => par.Value is not null)
            .ToDictionary(par => par.Key, par => par.Value!);
        if (porLeer.Count > 0)
        {
            var leidas = await empresasContext.Empresas
                .Where(e => porLeer.Contains(e.Id))
                .Select(e => new { e.Id, e.RazonSocial })
                .ToListAsync(cancellationToken);
            foreach (var empresa in leidas)
                nombresPorEmpresa[empresa.Id] = empresa.RazonSocial;
        }

        return alertas
            .Select(a => a.EmpresaId is { } empresaId && nombresPorEmpresa.TryGetValue(empresaId, out var nombre)
                ? a with { EmpresaNombre = nombre }
                : a)
            .ToList();
    }

    /// <summary>
    /// Requisitos de los eventos que les faltan a los Trabajadores asignados a ellos (voluntarios o no, de la Empresa o
    /// de una Subcontrata): desde la asignación y mientras el evento es futuro o vigente (decisión 2026-10-16), lo que pide
    /// cuenta para su cumplimiento en el Centro del evento, aunque no tengan Asignación a ese Centro, porque
    /// participar en un evento no la crea. Mismo criterio de falta que el de los Centros: ningún documento
    /// operativo de ese Tipo.
    /// </summary>
    private async Task<List<DocumentoFaltanteDto>> FaltantesPorEventosAsync(
        IReadOnlyList<Guid>? trabajadorIdsVisibles, IReadOnlyList<Guid>? centroIdsVisibles, DateOnly hoy,
        Dictionary<Guid, Guid?> empresaIdPorTrabajador, CancellationToken cancellationToken)
    {
        var requisitos = await RequisitosDeEventos
            .DeEventosQueLosAportan(
                trabajadoresContext.Trabajadores, proyectosContext, requisitosEventoContext.ProyectosRequisitos,
                tiposDocumentoContext.TiposDocumento, hoy)
            .Where(r => trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(r.TrabajadorId))
            .Where(r => centroIdsVisibles == null || centroIdsVisibles.Contains(r.CentroId))
            .ToListAsync(cancellationToken);
        // P1-X2, como el resto de faltantes de Centro: un Centro sin gestión CAE no exige nada, tampoco por sus eventos.
        var sinGestionCae = await CentrosSinGestionCae.FiltrarAsync(
            centrosContext, requisitos.Select(r => r.CentroId), cancellationToken);
        requisitos = requisitos.Where(r => !sinGestionCae.Contains(r.CentroId)).ToList();
        if (requisitos.Count == 0)
            return [];

        var trabajadorIds = requisitos.Select(r => r.TrabajadorId).Distinct().ToList();
        var tipoIds = requisitos.Select(r => r.TipoDocumentoId).Distinct().ToList();
        var conDocumento = (await documentosContext.Documentos.Operativos()
                .Where(d => d.TrabajadorId != null
                    && trabajadorIds.Contains(d.TrabajadorId.Value)
                    && tipoIds.Contains(d.TipoDocumentoId))
                .Select(d => new { TrabajadorId = d.TrabajadorId!.Value, d.TipoDocumentoId })
                .ToListAsync(cancellationToken))
            .Select(d => (d.TrabajadorId, d.TipoDocumentoId))
            .ToHashSet();

        var pendientes = requisitos.Where(r => conDocumento.Contains((r.TrabajadorId, r.TipoDocumentoId)) == false).ToList();
        if (pendientes.Count == 0)
            return [];

        var centroIds = pendientes.Select(r => r.CentroId).Distinct().ToList();
        var nombresCentro = await centrosContext.Centros
            .Where(c => centroIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Nombre, cancellationToken);
        var tipoIdsPendientes = pendientes.Select(r => r.TipoDocumentoId).Distinct().ToList();
        var nombresTipo = await tiposDocumentoContext.TiposDocumento
            .Where(t => tipoIdsPendientes.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        foreach (var requisito in pendientes)
            empresaIdPorTrabajador.TryAdd(requisito.TrabajadorId, requisito.EmpresaId);

        return pendientes
            .Where(r => nombresCentro.ContainsKey(r.CentroId) && nombresTipo.ContainsKey(r.TipoDocumentoId))
            .Select(r => new DocumentoFaltanteDto(
                r.TrabajadorId, r.TrabajadorNombre, r.CentroId, nombresCentro[r.CentroId], r.TipoDocumentoId, nombresTipo[r.TipoDocumentoId]))
            .ToList();
    }

    /// <summary>
    /// Delegado en <see cref="IDocumentosFaltantesService"/> (Fase B5): la
    /// misma regla de "qué le falta a un Trabajador en un Centro" que ahora
    /// también usa el preflight de asignación en lote — antes vivía
    /// duplicada en un método privado de esta clase.
    /// </summary>
    private async Task<List<AlertaDto>> ObtenerFaltantesAsync(
        IReadOnlyList<Guid>? trabajadorIdsVisibles, IReadOnlyList<Guid>? centroIdsVisibles,
        IQueryable<Guid> voluntariosInactivos, DateOnly hoy, CancellationToken cancellationToken)
    {
        // PR 9 del estado materializado: en un Tenant completo y con filas fiables, los pares exigidos que están en Faltante
        // (la misma regla de abajo, ya aplicada al escribirlos) con el alcance de quien mira aplicado al leer. Si el lector no
        // puede servirlos, el cálculo de siempre, que no se ha tocado.
        if (await lector.FaltantesDeTrabajadoresAsync(trabajadorIdsVisibles, centroIdsVisibles, cancellationToken) is { } leidos)
            return leidos
                // En el orden del registro (el Cliente empresarial del Centro es el undécimo y el duodécimo valor).
                .Select(f => new AlertaDto(
                    null, f.TrabajadorId, f.TrabajadorNombre, f.TipoDocumentoId, f.TipoDocumentoNombre, null,
                    EstadoDocumento.Faltante, null, f.CentroNombre, f.CentroId, f.ClienteEmpresarialId, f.ClienteNombre,
                    EmpresaId: f.EmpresaId))
                .ToList();

        var asignacionesActivas = await (
            from asignacion in asignacionesContext.Asignaciones
            where asignacion.FechaBaja == null
            where centroIdsVisibles == null || centroIdsVisibles.Contains(asignacion.CentroId)
            where trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(asignacion.TrabajadorId)
            where voluntariosInactivos.Contains(asignacion.TrabajadorId) == false
            join trabajador in trabajadoresContext.Trabajadores on asignacion.TrabajadorId equals trabajador.Id
            join centro in centrosContext.Centros on asignacion.CentroId equals centro.Id
            select new
            {
                TrabajadorId = trabajador.Id,
                TrabajadorNombre = trabajador.Nombre + " " + trabajador.Apellidos,
                CentroId = centro.Id,
                centro.Nombre,
                trabajador.EmpresaId,
                trabajador.TipoContratacion
            })
            .Distinct()
            .ToListAsync(cancellationToken);

        var empresaIdPorTrabajador = asignacionesActivas
            .GroupBy(a => a.TrabajadorId)
            .ToDictionary(g => g.Key, g => g.First().EmpresaId);

        var parejas = asignacionesActivas
            .Select(a => new ParejaTrabajadorCentro(a.TrabajadorId, a.TrabajadorNombre, a.CentroId, a.Nombre, a.TipoContratacion))
            .ToList();

        IReadOnlyList<DocumentoFaltanteDto> faltantesPorCentro = parejas.Count == 0
            ? []
            : await documentosFaltantesService.CalcularAsync(parejas, cancellationToken);
        var faltantesPorEvento = await FaltantesPorEventosAsync(
            trabajadorIdsVisibles, centroIdsVisibles, hoy, empresaIdPorTrabajador, cancellationToken);
        var faltantes = faltantesPorCentro
            .Concat(faltantesPorEvento)
            .DistinctBy(f => (f.TrabajadorId, f.CentroId, f.TipoDocumentoId))
            .ToList();
        if (faltantes.Count == 0)
            return [];

        // El par (Trabajador, Centro) ya viene exacto de documentosFaltantesService —
        // a diferencia de las alertas de vigencia, aquí no hace falta "elegir uno
        // entre varios", solo resolver el Cliente del Centro exacto que faltó.
        var centroIds = faltantes.Select(f => f.CentroId).Distinct().ToList();
        var clientePorCentro = await (
            from centro in centrosContext.Centros
            where centroIds.Contains(centro.Id)
            // F3b — ClienteId ahora repunta contra Empresas.
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
            select new { centro.Id, ClienteId = cliente.Id, cliente.RazonSocial })
            .ToDictionaryAsync(x => x.Id, x => (x.ClienteId, x.RazonSocial), cancellationToken);

        return faltantes
            .Select(f =>
            {
                var (clienteId, clienteNombre) = clientePorCentro.TryGetValue(f.CentroId, out var cliente)
                    ? (cliente.ClienteId, cliente.RazonSocial)
                    : ((Guid?)null, (string?)null);

                return new AlertaDto(
                    DocumentoId: null,
                    f.TrabajadorId,
                    f.TrabajadorNombre,
                    f.TipoDocumentoId,
                    f.TipoDocumentoNombre,
                    FechaVencimiento: null,
                    EstadoDocumento.Faltante,
                    ArchivoUrl: null,
                    f.CentroNombre,
                    CentroId: f.CentroId,
                    ClienteId: clienteId,
                    ClienteNombre: clienteNombre,
                    EmpresaId: empresaIdPorTrabajador.GetValueOrDefault(f.TrabajadorId));
            })
            .ToList();
    }
}
