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
/// <param name="IdsDeClientesEmpresariales">
/// Opcional: solo las alertas atribuidas (<see cref="AlertaDto.ClienteId"/>) a estos Clientes empresariales, con la misma
/// atribución y el mismo alcance de quien mira que sin filtro. <c>null</c> (por defecto) calcula todas, como siempre; una lista
/// vacía no devuelve ninguna. El filtro estrecha las lecturas (Centros de esos Clientes y Trabajadores asignados a ellos),
/// pero no cambia qué es una alerta ni a quién se atribuye: una alerta de vigencia de un Trabajador cuyo Cliente principal es otro
/// no cuenta aquí, y las de Empresa (sin Cliente empresarial) no se calculan. Con filtro nunca se devuelven alertas sin Cliente
/// empresarial (<see cref="AlertaDto.ClienteId"/> <c>null</c>), tampoco la faltante de un Centro visible cuya Empresa no se lee:
/// todo el resultado pasa por un filtro final por <see cref="AlertaDto.ClienteId"/>.
/// </param>
/// <param name="UnaPorClienteEmpresarial">
/// Para agrupar por Cliente empresarial (su listado). Por defecto, un documento da una sola alerta, con la fecha que manda. Con
/// <c>true</c>, da una por cada Cliente empresarial con algún Centro que adelanta su vencimiento, con la fecha y los Centros de ese
/// Cliente, y además la de su Cliente principal si ya avisa por su fecha propia: el plazo de un Centro no cuenta contra otro Cliente
/// empresarial. Sin adelantos, el resultado es el mismo.
/// </param>
[AreaDelEncargo("Alertas")]
public record ObtenerAlertasQuery(IReadOnlyList<Guid>? IdsDeClientesEmpresariales = null, bool UnaPorClienteEmpresarial = false)
    : IRequest<IReadOnlyList<AlertaDto>>;

/// <param name="CentroId">
/// Se rellena para alertas de "documento faltante" con el Centro de Trabajo del par evaluado.
/// Para alertas de vigencia de un Trabajador se usa el Centro que pone la fecha que manda si es uno el que la adelanta
/// (<paramref name="Adelanto"/>) y, si manda la fecha propia, el de la Asignación activa más reciente
/// entre los Centros visibles del Trabajador (<see cref="IResolverClientePrincipalService"/>),
/// o null si no hay ninguna candidata.
/// </param>
/// <param name="ClienteId">
/// Empresa titular del Centro de Trabajo resuelto en <see cref="CentroId"/>.
/// Se usa para agrupar las alertas por situación en Inicio.
/// </param>
/// <param name="FechaVencimiento">
/// La fecha que manda: la propia del documento o, si la periodicidad de algún Centro de Trabajo visible la adelanta, la más
/// temprana (<paramref name="Adelanto"/>). <see cref="Estado"/> se calcula con ella.
/// </param>
/// <param name="Adelanto">
/// Los Centros de Trabajo visibles que adelantan el vencimiento y la fecha propia del documento; <c>null</c> si manda la propia.
/// En las de un Trabajador, <see cref="CentroId"/> es uno de los que ponen la fecha más temprana.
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
    string? EmpresaNombre = null,
    VencimientoAdelantado? Adelanto = null)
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

        return await CalcularAsync(trabajadorIdsVisibles, centroIdsVisibles, empresaIdsVisibles, cancellationToken,
            request.IdsDeClientesEmpresariales, request.UnaPorClienteEmpresarial);
    }

    /// <summary>
    /// Punto de entrada explícito (sin pasar por MediatR ni por
    /// <see cref="IAlcanceDatosService"/>, que depende del usuario de la
    /// sesión actual y no existe fuera de una petición HTTP/circuito) para
    /// quien ya dispone de las listas de Trabajadores, Centros y Empresas visibles.
    /// <c>null</c> indica que la dimensión correspondiente se lee sin restricción. Usado por
    /// <c>EnvioAlertasVencimientoHostedService</c> (Infrastructure) para un
    /// resumen diario por correo sin cartera, dentro de un
    /// <c>AmbitoTenantExplicito</c> ya establecido por tenant. <paramref name="idsDeClientesEmpresariales"/> es el filtro opcional de
    /// <see cref="ObtenerAlertasQuery.IdsDeClientesEmpresariales"/>; <paramref name="unaPorClienteEmpresarial"/>, el de
    /// <see cref="ObtenerAlertasQuery.UnaPorClienteEmpresarial"/>.
    /// </summary>
    public async Task<IReadOnlyList<AlertaDto>> CalcularAsync(
        IReadOnlyList<Guid>? trabajadorIdsVisibles, IReadOnlyList<Guid>? centroIdsVisibles,
        IReadOnlyList<Guid>? empresaIdsVisibles, CancellationToken cancellationToken,
        IReadOnlyList<Guid>? idsDeClientesEmpresariales = null, bool unaPorClienteEmpresarial = false)
    {
        // Con filtro por Cliente empresarial, solo se leen los Centros de esos Clientes (faltantes: su Cliente es el del Centro) y
        // los Trabajadores con Asignación activa a alguno (vigencia: el Cliente principal, y el del Centro que adelanta un plazo, salen
        // de una Asignación activa a un Centro visible, así que sin ella no puede ser uno de estos). El Cliente principal se sigue
        // resolviendo contra TODOS los Centros visibles y el resultado se filtra al final por ClienteId: la atribución no cambia.
        var trabajadoresDeVigencia = trabajadorIdsVisibles;
        var centrosDeFaltantes = centroIdsVisibles;
        if (idsDeClientesEmpresariales is not null)
        {
            if (idsDeClientesEmpresariales.Count == 0)
                return [];

            var centrosDeLosClientes = await centrosContext.Centros
                .Where(c => idsDeClientesEmpresariales.Contains(c.ClienteId))
                .Where(c => centroIdsVisibles == null || centroIdsVisibles.Contains(c.Id))
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);
            if (centrosDeLosClientes.Count == 0)
                return [];

            centrosDeFaltantes = centrosDeLosClientes;
            trabajadoresDeVigencia = await asignacionesContext.Asignaciones
                .Where(a => a.FechaBaja == null && centrosDeLosClientes.Contains(a.CentroId))
                .Where(a => trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(a.TrabajadorId))
                .Select(a => a.TrabajadorId)
                .Distinct()
                .ToListAsync(cancellationToken);
        }

        var parametros = await configuracionContext.LeerVigenciaAsync(tiposDocumentoContext, cancellationToken, memoParametros);
        var hoy = DiaDeNegocio.Hoy();

        // Un documento con vencimiento más allá del umbral ámbar es SIEMPRE
        // Vigente (ver CalculadoraEstadoDocumento) y el filtro de más abajo lo
        // descarta igual — pero antes se traía de PostgreSQL primero y se
        // descartaba en memoria. Este límite superior acota la consulta al
        // universo que puede alertar (Vencido no tiene límite inferior: un
        // documento caducado hace años debe seguir alertando, por eso el
        // filtro es solo por arriba).
        var fechaLimiteAlerta = DocumentosConAlertaDeVigencia.FechaLimite(hoy, parametros.Sistema);

        // Un voluntario inactivo, sin evento vigente ni futuro, no se borra; pero sus vencimientos no avisan.
        var voluntariosInactivos = ActividadVoluntarios.VoluntariosInactivosIds(trabajadoresContext.Trabajadores, proyectosContext, hoy);

        var documentosDeTrabajador = DocumentosConAlertaDeVigencia.DeTrabajador(
            documentosContext, trabajadoresContext, tiposDocumentoContext, proyectosContext, trabajadoresDeVigencia, hoy);
        var documentosDeEmpresa = DocumentosConAlertaDeVigencia.DeEmpresaConCualquierVigencia(
            documentosContext, empresasContext, tiposDocumentoContext, empresaIdsVisibles);

        // Los que un Centro visible adelanta hasta dentro del aviso, que por su fecha propia aún no avisarían o lo harían más tarde.
        var adelantados = await VencimientosEnCentros.LeerAdelantadosAsync(
            documentosDeTrabajador, idsDeClientesEmpresariales is null ? documentosDeEmpresa : null,
            tiposDocumentoContext, asignacionesContext, centrosContext, trabajadoresContext,
            centroIdsVisibles, desde: null, hasta: fechaLimiteAlerta, cancellationToken);

        var vigenciaFilas = await (
            from documento in QueAvisan(documentosDeTrabajador, fechaLimiteAlerta, adelantados)
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            // El nombre de la Empresa del Trabajador en la misma consulta (la misma lectura de Empresas, bajo RLS, que hacía
            // la búsqueda por lote del final): sin fila visible, ninguno, como allí.
            join empresa in empresasContext.Empresas on trabajador.EmpresaId equals (Guid?)empresa.Id into empresasDelTrabajador
            from empresa in empresasDelTrabajador.DefaultIfEmpty()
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

        EstadoDocumento EstadoEn(DateOnly fecha, Guid tipoId) => CalculadoraEstadoDocumento.Calcular(
            VigenciaDocumento.VenceEl(fecha), hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(tipoId));

        var alertasVigenciaSinCliente = vigenciaFilas
            .Select(f =>
            {
                var adelanto = adelantados.GetValueOrDefault(f.DocumentoId);
                var fecha = FechaQueManda(f.FechaVencimiento, adelanto);
                return new AlertaDto(
                    f.DocumentoId, f.TrabajadorId, f.TrabajadorNombre, f.TipoDocumentoId, f.TipoDocumentoNombre,
                    fecha, EstadoEn(fecha, f.TipoDocumentoId), f.ArchivoUrl, CentroNombre: null, EmpresaId: f.EmpresaId, Adelanto: adelanto);
            })
            .Where(a => a.Estado is EstadoDocumento.Proximo or EstadoDocumento.Urgente or EstadoDocumento.Vencido or EstadoDocumento.EnToleranciaMensual)
            .ToList();

        var clientePrincipalPorTrabajador = await resolverClientePrincipal.ResolverPorTrabajadorAsync(
            alertasVigenciaSinCliente.Select(a => a.TrabajadorId!.Value).Distinct().ToList(), centroIdsVisibles, cancellationToken);

        var nombresDeCliente = await NombresDeLosClientesQueAdelantanAsync(
            alertasVigenciaSinCliente, clientePrincipalPorTrabajador.Values, cancellationToken);

        AlertaDto AlPrincipal(AlertaDto a) =>
            clientePrincipalPorTrabajador.TryGetValue(a.TrabajadorId!.Value, out var principal)
                ? a with { CentroId = principal.CentroId, ClienteId = principal.ClienteId, ClienteNombre = principal.ClienteNombre }
                : a;

        // El plazo de un Centro es del Cliente empresarial de ese Centro, no del principal del Trabajador. Con varios Centros en la
        // fecha más temprana se prefiere el principal. Sin nombre legible del Cliente, se queda en el principal, como siempre.
        AlertaDto AlDelCentroQueAdelanta(AlertaDto a)
        {
            var conPrincipal = AlPrincipal(a);
            if (a.Adelanto is not { } adelanto)
                return conPrincipal;

            var centro = adelanto.Centros.Where(c => c.Fecha == adelanto.Fecha)
                .OrderByDescending(c => c.CentroId == conPrincipal.CentroId)
                .ThenByDescending(c => c.ClienteEmpresarialId == conPrincipal.ClienteId)
                .First();
            return nombresDeCliente.TryGetValue(centro.ClienteEmpresarialId, out var nombre)
                ? a with { CentroId = centro.CentroId, ClienteId = centro.ClienteEmpresarialId, ClienteNombre = nombre }
                : conPrincipal;
        }

        // Una por Cliente empresarial (legible) que adelanta y la del principal por la fecha propia, si avisa y no es uno de ellos.
        IEnumerable<AlertaDto> UnaPorCliente(AlertaDto a)
        {
            if (a.Adelanto is not { } adelanto)
                return [AlPrincipal(a)];

            var alertas = adelanto.Centros.GroupBy(c => c.ClienteEmpresarialId).Where(g => nombresDeCliente.ContainsKey(g.Key)).Select(delCliente =>
            {
                var suyo = adelanto with { Centros = delCliente.ToList() };
                return AlDelCentroQueAdelanta(a with { FechaVencimiento = suyo.Fecha, Estado = EstadoEn(suyo.Fecha, a.TipoDocumentoId), Adelanto = suyo });
            }).ToList();
            if (adelanto.FechaDelDocumento is { } propia && propia <= fechaLimiteAlerta)
            {
                var porSuFecha = AlPrincipal(a with { FechaVencimiento = propia, Estado = EstadoEn(propia, a.TipoDocumentoId), Adelanto = null });
                if (alertas.All(x => x.ClienteId != porSuFecha.ClienteId))
                    alertas.Add(porSuFecha);
            }

            return alertas;
        }

        var alertasVigencia = unaPorClienteEmpresarial
            ? alertasVigenciaSinCliente.SelectMany(UnaPorCliente)
            : alertasVigenciaSinCliente.Select(AlDelCentroQueAdelanta);

        var alertasFaltantes = await ObtenerFaltantesAsync(
            trabajadorIdsVisibles, centrosDeFaltantes, voluntariosInactivos, hoy, cancellationToken);

        // La vigencia de un documento de Empresa no depende de que tenga personas asignadas a un Centro.
        // Se conserva como sujeto la Empresa; no se inventa un Trabajador ni un Cliente empresarial principal.
        // Con filtro por Cliente empresarial no se calcula: no tiene Cliente empresarial al que atribuirse.
        var consultaDocumentosEmpresa =
            from documento in QueAvisan(documentosDeEmpresa, fechaLimiteAlerta, adelantados)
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
            };
        var documentosEmpresa = idsDeClientesEmpresariales is null
            ? await consultaDocumentosEmpresa.ToListAsync(cancellationToken)
            : Vacia(consultaDocumentosEmpresa);
        var alertasEmpresa = documentosEmpresa.Select(d =>
        {
            var adelanto = adelantados.GetValueOrDefault(d.Id);
            var fecha = FechaQueManda(d.FechaVencimiento, adelanto);
            return new AlertaDto(
                d.Id, null, string.Empty, d.TipoId, d.Nombre, fecha, EstadoEn(fecha, d.TipoId),
                d.ArchivoUrl, CentroNombre: null, EmpresaId: d.EmpresaId, EmpresaNombre: d.RazonSocial, Adelanto: adelanto);
        });

        // Con filtro por Cliente empresarial, un único filtro final por ClienteId sobre todo lo combinado: decide las de vigencia
        // (su Cliente principal puede ser otro) y es defensa en profundidad para las faltantes, ya estrechadas a los Centros de
        // esos Clientes; también deja fuera la faltante de un Centro visible cuya Empresa no se lee (ClienteId null).
        var combinadas = alertasVigencia
            .Concat(alertasFaltantes)
            .Concat(alertasEmpresa)
            .Where(a => a.Estado != EstadoDocumento.Vigente)
            .Where(a => idsDeClientesEmpresariales is null
                || (a.ClienteId is { } clienteEmpresarialId && idsDeClientesEmpresariales.Contains(clienteEmpresarialId)))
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

    // Los que vencen dentro del aviso por su fecha propia (que por CK_Documentos_EstadoVigenciaCoherente son siempre VenceEnFecha) o
    // porque un Centro la adelanta. Sin adelantos, la consulta es la de siempre.
    private static IQueryable<Documento> QueAvisan(
        IQueryable<Documento> documentos, DateOnly fechaLimite, IReadOnlyDictionary<Guid, VencimientoAdelantado> adelantados)
    {
        if (adelantados.Count == 0)
            return documentos.Where(d => d.FechaVencimiento != null && d.FechaVencimiento <= fechaLimite);

        var idsAdelantados = adelantados.Keys.ToList();
        return documentos.Where(d =>
            (d.FechaVencimiento != null && d.FechaVencimiento <= fechaLimite) || idsAdelantados.Contains(d.Id));
    }

    // Un adelanto es siempre anterior a la fecha propia; sin él, QueAvisan solo deja filas con fecha.
    private static DateOnly FechaQueManda(DateOnly? delDocumento, VencimientoAdelantado? adelanto) => adelanto?.Fecha ?? delDocumento!.Value;

    // La razón social de los Clientes empresariales cuyos Centros adelantan algún plazo. Los principales ya vienen con la suya, así
    // que solo se lee (una vez) si hay alguno más; el que no se puede leer no aparece.
    private async Task<IReadOnlyDictionary<Guid, string>> NombresDeLosClientesQueAdelantanAsync(
        IEnumerable<AlertaDto> alertas, IEnumerable<ClientePrincipalTrabajador> principales, CancellationToken cancellationToken)
    {
        var nombres = new Dictionary<Guid, string>();
        foreach (var principal in principales)
            nombres.TryAdd(principal.ClienteId, principal.ClienteNombre);

        var sinNombre = alertas.SelectMany(a => a.Adelanto?.Centros ?? []).Select(c => c.ClienteEmpresarialId)
            .Where(id => !nombres.ContainsKey(id)).Distinct().ToList();
        if (sinNombre.Count == 0)
            return nombres;

        var leidos = await empresasContext.Empresas
            .Where(e => sinNombre.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToListAsync(cancellationToken);
        foreach (var leido in leidos)
            nombres[leido.Id] = leido.RazonSocial;
        return nombres;
    }

    // Lista vacía del tipo anónimo de una consulta que no se ejecuta.
    private static List<T> Vacia<T>(IQueryable<T> _) => [];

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
                    ? cliente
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
                    clienteId,
                    ClienteNombre: clienteNombre,
                    EmpresaId: empresaIdPorTrabajador.GetValueOrDefault(f.TrabajadorId));
            })
            .ToList();
    }
}
