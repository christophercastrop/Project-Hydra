using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Visitas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerVisitas;

/// <param name="VisitaId">
/// Solo esa Visita: lo usa /visitas para refrescar una fila en sitio tras guardar su edición. Se
/// aplica después del alcance, así que solo puede estrechar: un id fuera del alcance devuelve vacío.
/// </param>
/// <param name="EstadosDocumentacion">
/// Estados de la columna «Documentación» que se quieren ver (franja de estado del listado). Vacío o
/// <c>null</c>: todos. Se combina con los demás filtros: con <c>SoloActivas</c> una cancelada no sale
/// aunque se pida <see cref="EstadoDocumentacionVisita.Cancelada"/>.
/// </param>
/// <param name="ConRecuentosPorEstado">
/// Rellena <c>ResultadoPaginado.RecuentosPorEstado</c>: Visitas por estado de la documentación con los demás
/// filtros aplicados y sin el de estado. Los cuatro estados parten la lista, así que su suma es el total.
/// </param>
/// <param name="SoloPorEmpezar">
/// Solo las Visitas que aún no han empezado. <c>SoloUrgentes</c> no las separa, porque el listado también
/// quiere ver en ese filtro las que están en curso; <see cref="GestionesUrgentesDeVisita"/> no las cuenta.
/// </param>
[AreaDelEncargo("Visitas")]
public record ObtenerVisitasQuery(
    string? Busqueda, bool SoloActivas, bool? NotificadoCliente, bool SoloUrgentes = false, int Pagina = 1, int TamanoPagina = 20,
    string? OrdenarPor = null, bool Descendente = false, Guid? VisitaId = null,
    IReadOnlyCollection<EstadoDocumentacionVisita>? EstadosDocumentacion = null, bool ConRecuentosPorEstado = false,
    string? ClienteFiltro = null, string? EmpresaFiltro = null, int? VentanaDias = null, bool AgruparPorCliente = false,
    bool SoloPorEmpezar = false)
    : IRequest<ResultadoPaginado<VisitaListaDto>>;

/// <summary>
/// Todas las Visitas urgentes que el usuario puede ver, sin página: lo que enseñan /bandeja y Mi trabajo. El aviso
/// de la vigilancia horaria enlaza allí, así que un tope aquí dejaría contar una gestión que la cola no enseña. Lo
/// acota el propio criterio, <see cref="GestionesUrgentesDeVisita.ConsultaCandidatas"/>: solo trae las Visitas por
/// empezar dentro de la ventana de aviso.
/// </summary>
[AreaDelEncargo("Visitas")]
public record ObtenerVisitasUrgentesQuery : IRequest<IReadOnlyList<VisitaListaDto>>;

public record VisitaListaDto(
    Guid Id,
    Guid CentroId,
    string CentroNombre,
    Guid ClienteId,
    string ClienteRazonSocial,
    Guid EmpresaId,
    string EmpresaRazonSocial,
    DateOnly FechaInicio,
    DateOnly FechaFin,
    int TotalTrabajadores,
    // Lo que dicen los documentos HOY (calculado): todos los exigidos están vigentes. Ya no
    // decide la columna «Documentación» —eso es DocumentacionGestionadaEnUtc—; solo dice,
    // en una Visita por gestionar, si el paquete se puede enviar ya o falta papel.
    bool DocumentacionCompleta,
    bool NotificadoCliente,
    OrigenVisita Origen,
    NivelUrgenciaVisita NivelUrgencia,
    // P1-X2: en un Centro sin gestión CAE no hay documentación que completar;
    // la columna no debe decir «por gestionar» ni «completa».
    bool CentroRequiereGestionCae = true,
    // FS-11: la Visita cancelada solo aparece en el historial (sin SoloActivas).
    bool EstaCancelada = false,
    string? MotivoCancelacion = null,
    // Matriz de antelación sellada en la Visita (la misma que el detalle):
    // null mientras no haya solicitud de origen medida y expediente completo.
    TramoAntelacion? Tramo = null,
    decimal? AntelacionNominalHoras = null,
    decimal? AntelacionEfectivaHoras = null,
    // Versión de la Visita tal como la ve la lista: «Reactivar» la devuelve en el Command.
    Guid Version = default,
    // Quién entra, «Nombre Apellidos» por apellidos: lo que abre el recuento de la columna
    // «Trabajadores». Solo nombres de Trabajadores visibles y sin DNI.
    IReadOnlyList<string>? Trabajadores = null,
    // Estado GUARDADO en la Visita (Visita.DocumentacionGestionadaEnUtc): cuándo se envió el
    // paquete de acreditación o se marcó a mano. Null = por gestionar.
    DateTime? DocumentacionGestionadaEnUtc = null, int? TrabajadoresListos = null,
    EstadoDocumento? PeorEstadoDocumental = null, TimeOnly? HoraEstimadaAcceso = null)
{
    /// <summary>
    /// Lo que la columna «Documentación» pinta en rojo: ni cancelada, ni en un
    /// Centro sin gestión CAE (no hay documentación que gestionar), ni con la
    /// documentación ya gestionada. Depende del estado guardado en la Visita, no de
    /// si los documentos están vigentes (decisión del propietario, 2026-10-09): una
    /// Visita con todo vigente sigue por gestionar hasta que se envía el paquete o se
    /// marca a mano, y vuelve a estarlo al añadir o quitar un Trabajador o al quitar la marca.
    /// Es lo que ordena <see cref="ObtenerVisitasQuery.OrdenarPor"/> =
    /// <c>PorGestionar</c>.
    /// </summary>
    public bool PorGestionar => !EstaCancelada && CentroRequiereGestionCae && DocumentacionGestionadaEnUtc is null;
}

/// <summary>
/// «Por gestionar» sale del estado guardado en la Visita y se ordena y pagina en SQL.
/// Lo que sigue describe solo <c>DocumentacionCompleta</c>, el dato calculado que acompaña
/// a una Visita por gestionar.
/// <para/>
/// Igual que Dashboard/Alertas, el semáforo de cada Documento se calcula en
/// memoria con CalculadoraEstadoDocumento — nunca en SQL — para que nunca
/// pueda haber un resultado distinto entre pantallas. "Documentación
/// completa" de la Empresa exige que exista, para cada TipoDocumento
/// obligatorio de ámbito Empresa (EsObligatorio = true), al menos un
/// Documento de ese tipo en estado Vigente o SinCaducidad — un tipo obligatorio
/// sin ningún Documento cuenta como pendiente de gestionar, igual que uno
/// vencido. Para cada Trabajador de la visita se usa el criterio anterior
/// (al menos un Documento y todos Vigente/SinCaducidad) porque EsObligatorio
/// todavía no se aplica a documentos de Trabajador.
/// </summary>
public class ObtenerVisitasQueryHandler(ICentrosQueryContext centrosContext, IConfiguracionQueryContext configuracionContext, IDocumentosQueryContext documentosContext, IEmpresasQueryContext empresasContext, ITiposDocumentoQueryContext tiposDocumentoContext, IVisitasQueryContext visitasContext, IAlcanceDatosService alcanceDatos, ITrabajadoresQueryContext trabajadoresContext, MemoParametrosSistema? memoParametros = null)
    : IRequestHandler<ObtenerVisitasQuery, ResultadoPaginado<VisitaListaDto>>,
      IRequestHandler<ObtenerVisitasUrgentesQuery, IReadOnlyList<VisitaListaDto>>
{
    public async Task<ResultadoPaginado<VisitaListaDto>> Handle(ObtenerVisitasQuery request, CancellationToken cancellationToken) =>
        await CalcularAsync(request, await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken),
            despuesDeId: null, filtrarNombresPorTrabajador: true, cancellationToken);

    public async Task<IReadOnlyList<VisitaListaDto>> Handle(ObtenerVisitasUrgentesQuery request, CancellationToken cancellationToken) =>
        await LeerTodasAsync(
            GestionesUrgentesDeVisita.ConsultaCandidatas(), await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken),
            filtrarNombresPorTrabajador: true, cancellationToken);

    /// <summary>
    /// El listado con el alcance de Centros ya resuelto. <see cref="Handle"/> lo resuelve para el
    /// usuario de la sesión; un trabajo de fondo no tiene usuario, y por <see cref="IAlcanceDatosService"/>
    /// obtendría una lista vacía, así que llama aquí con <paramref name="centroIdsVisibles"/> a <c>null</c>:
    /// el Tenant entero, ya acotado por <see cref="AmbitoTenantExplicito"/> y por RLS (mismo patrón que
    /// <c>ObtenerAlertasQueryHandler.CalcularAsync</c>). Es un parámetro de este método y no un campo de
    /// <see cref="ObtenerVisitasQuery"/> para que ninguna sesión de usuario pueda pedir ese alcance.
    /// </summary>
    public Task<ResultadoPaginado<VisitaListaDto>> CalcularAsync(
        ObtenerVisitasQuery request, IReadOnlyList<Guid>? centroIdsVisibles, CancellationToken cancellationToken) =>
        CalcularAsync(request, centroIdsVisibles, despuesDeId: null, filtrarNombresPorTrabajador: false, cancellationToken);

    /// <summary>
    /// Todas las filas de <paramref name="request"/>, para quien decide sobre el conjunto entero y no
    /// enseña una página: el orden y la página de la petición no se usan, solo sus filtros y su tamaño.
    /// Cada página es una consulta aparte, sin instantánea común, así que se avanza por clave y no por
    /// desplazamiento: una fila que salga del conjunto entre dos lecturas no adelanta a las demás, y
    /// ninguna se pierde ni se repite. Se termina con una página incompleta, no comparando con el total:
    /// ese total ya es de otra lectura y puede haber bajado.
    /// </summary>
    public Task<IReadOnlyList<VisitaListaDto>> LeerTodasAsync(
        ObtenerVisitasQuery request, IReadOnlyList<Guid>? centroIdsVisibles, CancellationToken cancellationToken) =>
        LeerTodasAsync(request, centroIdsVisibles, filtrarNombresPorTrabajador: false, cancellationToken);

    private async Task<IReadOnlyList<VisitaListaDto>> LeerTodasAsync(
        ObtenerVisitasQuery request, IReadOnlyList<Guid>? centroIdsVisibles, bool filtrarNombresPorTrabajador,
        CancellationToken cancellationToken)
    {
        var primeraPagina = request with { Pagina = 1 };
        var visitas = new List<VisitaListaDto>();
        var ultimoId = Guid.Empty;
        IReadOnlyList<VisitaListaDto> pagina;
        do
        {
            pagina = (await CalcularAsync(primeraPagina, centroIdsVisibles, ultimoId, filtrarNombresPorTrabajador, cancellationToken)).Elementos;
            visitas.AddRange(pagina);
            if (pagina.Count > 0)
                ultimoId = pagina[^1].Id;
        }
        while (pagina.Count > 0 && pagina.Count == request.TamanoPagina);

        return visitas;
    }

    /// <summary>
    /// <see cref="ResultadoPaginado{T}.TotalElementos"/> del recorrido por clave: no se cuenta, porque
    /// <see cref="LeerTodasAsync"/> no lo lee. Negativo, para que nadie lo tome por un recuento real.
    /// </summary>
    private const int TotalNoCalculado = -1;

    /// <param name="despuesDeId">
    /// Con valor, ordena solo por Id y devuelve las filas con un Id mayor (la primera página de
    /// <see cref="LeerTodasAsync"/> parte de <see cref="Guid.Empty"/>); sin él, pagina por desplazamiento.
    /// En ese recorrido no se cuenta el total (<see cref="TotalNoCalculado"/>).
    /// </param>
    private async Task<ResultadoPaginado<VisitaListaDto>> CalcularAsync(
        ObtenerVisitasQuery request, IReadOnlyList<Guid>? centroIdsVisibles, Guid? despuesDeId,
        bool filtrarNombresPorTrabajador, CancellationToken cancellationToken)
    {
        var hoy = DiaDeNegocio.Hoy();
        var parametros = await configuracionContext.LeerParametrosSistemaAsync(memoParametros, cancellationToken);

        // F3b — ClienteId ahora repunta contra Empresas (join independiente
        // del de EmpresaId de abajo: son dos roles distintos sobre la misma tabla).
        var consulta = from visita in visitasContext.Visitas
                       join centro in centrosContext.Centros on visita.CentroId equals centro.Id
                       join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
                       join empresa in empresasContext.Empresas on centro.EmpresaId equals empresa.Id
                       select new { visita, centro, cliente, empresa };

        if (centroIdsVisibles is not null)
            consulta = consulta.Where(x => centroIdsVisibles.Contains(x.centro.Id));

        if (request.VisitaId is { } visitaId)
            consulta = consulta.Where(x => x.visita.Id == visitaId);

        var clientesSeleccionados = SeleccionFiltroVisitas.Leer(request.ClienteFiltro);
        var empresasSeleccionadas = SeleccionFiltroVisitas.Leer(request.EmpresaFiltro);
        if (clientesSeleccionados.Count > 0)
            consulta = consulta.Where(x => clientesSeleccionados.Contains(x.cliente.RazonSocial));
        if (empresasSeleccionadas.Count > 0)
            consulta = consulta.Where(x => empresasSeleccionadas.Contains(x.empresa.RazonSocial));
        if (request.VentanaDias is 0 or 7 or 14)
        {
            var hasta = hoy.AddDays(request.VentanaDias.Value);
            consulta = consulta.Where(x => x.visita.FechaFin >= hoy && x.visita.FechaInicio <= hasta);
        }

        // FS-11: una Visita cancelada no está activa ni es urgente, aunque sus
        // fechas lo digan. Sale de la lista activa, de Mi trabajo y de la
        // Bandeja (que piden SoloActivas/SoloUrgentes); el historial (sin
        // SoloActivas) la sigue mostrando, marcada como cancelada.
        if (request.SoloActivas || request.SoloUrgentes)
            consulta = consulta.Where(x => !x.visita.EstaCancelada);

        if (request.SoloActivas)
            consulta = consulta.Where(x => x.visita.FechaFin >= hoy);

        if (request.NotificadoCliente is not null)
            consulta = consulta.Where(x => x.visita.NotificadoCliente == request.NotificadoCliente);

        if (request.SoloUrgentes)
        {
            // Mismo criterio que CalculadoraUrgenciaVisita, expresado en SQL
            // para poder filtrar antes de paginar: activa (FechaFin >= hoy,
            // cubre también "en curso") y su inicio cae dentro de la ventana
            // de aviso (en días completos — Visita no registra hora, ver el
            // comentario de la propia calculadora).
            var limiteAviso = hoy.AddDays(parametros.HorasAvisoVisita / 24);
            consulta = consulta.Where(x => x.visita.FechaFin >= hoy && x.visita.FechaInicio <= limiteAviso);
        }

        if (request.SoloPorEmpezar)
            consulta = consulta.Where(x => x.visita.FechaInicio > hoy);

        if (!string.IsNullOrWhiteSpace(request.Busqueda))
        {
            var busqueda = request.Busqueda;
            consulta = consulta.Where(x =>
                TextoDeBusqueda.Contiene(x.centro.Nombre, busqueda) ||
                TextoDeBusqueda.Contiene(x.cliente.RazonSocial, busqueda) ||
                TextoDeBusqueda.Contiene(x.empresa.RazonSocial, busqueda));
        }

        // Para la franja de estado del listado: Visitas por estado de la documentación con los demás filtros
        // aplicados y ANTES de filtrar por estado, de modo que cada cifra diga cuántas quedarían al marcar ese
        // estado. Lleva los cuatro aunque alguno no tenga ninguna (0): «no hay» no es «no se contó». La clave
        // es la misma partición que pinta la columna «Documentación» (cancelada, Centro sin gestión CAE,
        // gestionada, por gestionar; en ese orden de precedencia).
        IReadOnlyDictionary<string, int>? recuentosPorEstado = null;
        if (request.ConRecuentosPorEstado)
        {
            var filasPorEstado = await consulta
                .GroupBy(x => x.visita.EstaCancelada ? (int)EstadoDocumentacionVisita.Cancelada
                    : x.centro.GestionCae == ModalidadGestionCae.SinGestionCae ? (int)EstadoDocumentacionVisita.SinGestionCae
                    : x.visita.DocumentacionGestionadaEnUtc != null ? (int)EstadoDocumentacionVisita.Gestionada
                    : (int)EstadoDocumentacionVisita.PorGestionar)
                .Select(grupo => new { Estado = grupo.Key, Filas = grupo.Count() })
                .ToDictionaryAsync(grupo => grupo.Estado, grupo => grupo.Filas, cancellationToken);
            recuentosPorEstado = Enum.GetValues<EstadoDocumentacionVisita>()
                .ToDictionary(estado => estado.ToString(), estado => filasPorEstado.GetValueOrDefault((int)estado));
        }

        if (request.EstadosDocumentacion is { Count: > 0 } estados)
        {
            var canceladas = estados.Contains(EstadoDocumentacionVisita.Cancelada);
            var sinGestionCae = estados.Contains(EstadoDocumentacionVisita.SinGestionCae);
            var gestionadas = estados.Contains(EstadoDocumentacionVisita.Gestionada);
            var porGestionar = estados.Contains(EstadoDocumentacionVisita.PorGestionar);
            consulta = consulta.Where(x =>
                (canceladas && x.visita.EstaCancelada) ||
                (sinGestionCae && !x.visita.EstaCancelada && x.centro.GestionCae == ModalidadGestionCae.SinGestionCae) ||
                (gestionadas && !x.visita.EstaCancelada && x.centro.GestionCae != ModalidadGestionCae.SinGestionCae && x.visita.DocumentacionGestionadaEnUtc != null) ||
                (porGestionar && !x.visita.EstaCancelada && x.centro.GestionCae != ModalidadGestionCae.SinGestionCae && x.visita.DocumentacionGestionadaEnUtc == null));
        }

        // El recorrido por clave (despuesDeId con valor) solo lo hace LeerTodasAsync, que se queda con los Elementos y termina
        // con una página incompleta, no comparando con el total: ahí el count(*) sería una ida por página que nadie lee (R-09).
        var total = despuesDeId is null ? await consulta.CountAsync(cancellationToken) : TotalNoCalculado;

        IReadOnlyDictionary<string, ResumenDeGrupo>? resumenPorGrupo = null;
        if (request.AgruparPorCliente && request.ConRecuentosPorEstado)
        {
            var grupos = await consulta.GroupBy(x => new
            {
                Grupo = x.cliente.Id,
                Estado = x.visita.EstaCancelada ? EstadoDocumentacionVisita.Cancelada
                    : x.centro.GestionCae == ModalidadGestionCae.SinGestionCae ? EstadoDocumentacionVisita.SinGestionCae
                    : x.visita.DocumentacionGestionadaEnUtc != null ? EstadoDocumentacionVisita.Gestionada
                    : EstadoDocumentacionVisita.PorGestionar
            }).Select(g => new { g.Key.Grupo, g.Key.Estado, Total = g.Count() }).ToListAsync(cancellationToken);
            resumenPorGrupo = grupos.GroupBy(g => g.Grupo).ToDictionary(g => g.Key.ToString(),
                g => new ResumenDeGrupo(g.Sum(e => e.Total), g.ToDictionary(e => e.Estado.ToString(), e => e.Total)));
        }

        // Lista blanca de columnas ordenables — ver ObtenerClientesQuery.
        // PorGestionar es la misma expresión que VisitaListaDto.PorGestionar, escrita sobre
        // las columnas: desde que el estado se guarda en la Visita se ordena y pagina en SQL
        // como las demás. «Por gestionar» primero en sentido descendente (true > false); a
        // igual estado, la que entra antes.
        var ordenada = (request.OrdenarPor, request.Descendente) switch
        {
            (nameof(VisitaListaDto.PorGestionar), false) => consulta
                .OrderBy(x => !x.visita.EstaCancelada && x.centro.GestionCae != ModalidadGestionCae.SinGestionCae && x.visita.DocumentacionGestionadaEnUtc == null)
                .ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.PorGestionar), true) => consulta
                .OrderByDescending(x => !x.visita.EstaCancelada && x.centro.GestionCae != ModalidadGestionCae.SinGestionCae && x.visita.DocumentacionGestionadaEnUtc == null)
                .ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.CentroNombre), false) => consulta.OrderBy(x => x.centro.Nombre),
            (nameof(VisitaListaDto.CentroNombre), true) => consulta.OrderByDescending(x => x.centro.Nombre),
            (nameof(VisitaListaDto.ClienteRazonSocial), false) => consulta.OrderBy(x => x.cliente.RazonSocial).ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.ClienteRazonSocial), true) => consulta.OrderByDescending(x => x.cliente.RazonSocial).ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.EmpresaRazonSocial), false) => consulta.OrderBy(x => x.empresa.RazonSocial).ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.EmpresaRazonSocial), true) => consulta.OrderByDescending(x => x.empresa.RazonSocial).ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.FechaInicio), true) => consulta.OrderByDescending(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.FechaFin), false) => consulta.OrderBy(x => x.visita.FechaFin),
            (nameof(VisitaListaDto.FechaFin), true) => consulta.OrderByDescending(x => x.visita.FechaFin),
            (nameof(VisitaListaDto.NotificadoCliente), false) => consulta.OrderBy(x => x.visita.NotificadoCliente).ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.NotificadoCliente), true) => consulta.OrderByDescending(x => x.visita.NotificadoCliente).ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.Origen), false) => consulta.OrderBy(x => x.visita.Origen).ThenBy(x => x.visita.FechaInicio),
            (nameof(VisitaListaDto.Origen), true) => consulta.OrderByDescending(x => x.visita.Origen).ThenBy(x => x.visita.FechaInicio),
            _ => consulta.OrderBy(x => x.visita.FechaInicio)
        };
        // Desempate estable: sin un criterio total, PostgreSQL puede devolver
        // las filas empatadas en distinto orden entre una página y otra, y al
        // paginar en SQL eso hace que una fila aparezca dos veces o no
        // aparezca nunca. El Id solo se ordena por sí solo en el recorrido por
        // clave de LeerTodasAsync; en un listado, cierra el orden que haya
        // elegido el usuario.
        if (request.AgruparPorCliente)
            ordenada = consulta.OrderBy(x => x.cliente.RazonSocial).ThenBy(x => x.cliente.Id).ThenBy(x => x.visita.FechaInicio);
        ordenada = despuesDeId is { } clave
            ? consulta.Where(x => x.visita.Id.CompareTo(clave) > 0).OrderBy(x => x.visita.Id)
            : ordenada.ThenBy(x => x.visita.Id);

        var filas = ordenada
            .Select(x => new
            {
                x.visita.Id,
                CentroId = x.centro.Id,
                CentroNombre = x.centro.Nombre,
                ClienteId = x.cliente.Id,
                ClienteRazonSocial = x.cliente.RazonSocial,
                EmpresaRazonSocial = x.empresa.RazonSocial,
                EmpresaId = x.empresa.Id,
                x.visita.FechaInicio,
                x.visita.FechaFin,
                x.visita.HoraEstimadaAcceso,
                x.visita.NotificadoCliente,
                x.visita.Origen,
                x.centro.GestionCae,
                x.visita.EstaCancelada,
                x.visita.MotivoCancelacion,
                x.visita.Tramo,
                x.visita.AntelacionNominalHoras,
                x.visita.AntelacionEfectivaHoras,
                x.visita.Version,
                x.visita.DocumentacionGestionadaEnUtc
            });

        var pagina = await filas
            .Skip((request.Pagina - 1) * request.TamanoPagina)
            .Take(request.TamanoPagina)
            .ToListAsync(cancellationToken);

        if (pagina.Count == 0)
            return new ResultadoPaginado<VisitaListaDto>([], total, request.Pagina, request.TamanoPagina) { RecuentosPorEstado = recuentosPorEstado, ResumenPorGrupo = resumenPorGrupo };

        var visitaIds = pagina.Select(p => p.Id).ToList();

        var trabajadoresPorVisita = await visitasContext.VisitasTrabajadores
            .Where(vt => visitaIds.Contains(vt.VisitaId))
            .Select(vt => new { vt.VisitaId, vt.TrabajadorId })
            .ToListAsync(cancellationToken);

        var trabajadorIdsImplicados = trabajadoresPorVisita.Select(t => t.TrabajadorId).Distinct().ToList();
        var empresaIdsImplicadas = pagina.Select(p => p.EmpresaId).Distinct().ToList();

        // D-7: el recuento y la preparación documental abarcan a todos los que entran.
        // La ventana de nombres y el CSV solo identifican a los Trabajadores visibles.
        var trabajadoresVisibles = filtrarNombresPorTrabajador
            ? await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken)
            : null;
        var trabajadoresParaMostrar = trabajadoresContext.Trabajadores
            .Where(t => trabajadorIdsImplicados.Contains(t.Id));
        if (trabajadoresVisibles is not null)
            trabajadoresParaMostrar = trabajadoresParaMostrar.Where(t => trabajadoresVisibles.Contains(t.Id));

        var nombresTrabajadores = await trabajadoresParaMostrar
            .OrderBy(t => t.Apellidos).ThenBy(t => t.Nombre)
            .Select(t => new { t.Id, NombreCompleto = t.Nombre + " " + t.Apellidos })
            .ToListAsync(cancellationToken);

        var vencimientosTrabajadores = await documentosContext.Documentos.Operativos()
            .Where(d => d.TrabajadorId != null && trabajadorIdsImplicados.Contains(d.TrabajadorId!.Value))
            .Select(d => new { TrabajadorId = d.TrabajadorId!.Value, d.EstadoVigencia, d.FechaVencimiento })
            .ToListAsync(cancellationToken);

        var vencimientosEmpresas = await documentosContext.Documentos.Operativos()
            .Where(d => d.EmpresaId != null && empresaIdsImplicadas.Contains(d.EmpresaId!.Value))
            .Select(d => new { EmpresaId = d.EmpresaId!.Value, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento })
            .ToListAsync(cancellationToken);

        var tiposObligatoriosEmpresa = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Empresa && t.Requerido == RequisitoDocumental.Si)
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        // Un documento sin vigencia confirmada no deja la documentación «OK»:
        // «no lo sé» no es «sí».
        bool DocumentacionOk(IEnumerable<(EstadoVigenciaDocumento Estado, DateOnly? Fecha)> vigencias)
        {
            var lista = vigencias.ToList();
            if (lista.Count == 0) return false;

            return lista.All(v =>
                CalculadoraEstadoDocumento.Calcular(v.Estado, v.Fecha, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias)
                    is EstadoDocumento.Vigente or EstadoDocumento.SinCaducidad);
        }

        bool TipoVigenteParaEmpresa(Guid empresaId, Guid tipoDocumentoId) =>
            vencimientosEmpresas
                .Where(v => v.EmpresaId == empresaId && v.TipoDocumentoId == tipoDocumentoId)
                .Any(v => CalculadoraEstadoDocumento.Calcular(v.EstadoVigencia, v.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias)
                    is EstadoDocumento.Vigente or EstadoDocumento.SinCaducidad);

        var elementos = pagina.Select(p =>
        {
            var trabajadorIdsDeEstaVisita = trabajadoresPorVisita
                .Where(t => t.VisitaId == p.Id)
                .Select(t => t.TrabajadorId)
                .ToList();

            var empresaOk = tiposObligatoriosEmpresa.Count == 0
                || tiposObligatoriosEmpresa.All(tipoId => TipoVigenteParaEmpresa(p.EmpresaId, tipoId));

            var trabajadoresOk = trabajadorIdsDeEstaVisita.All(trabajadorId =>
                DocumentacionOk(
                    vencimientosTrabajadores.Where(v => v.TrabajadorId == trabajadorId).Select(v => (v.EstadoVigencia, v.FechaVencimiento))));

            // La misma documentación que define DocumentacionCompleta y TrabajadoresListos, sin otra consulta ni otro universo.
            var estadosDocumentales = vencimientosTrabajadores
                .Where(v => trabajadorIdsDeEstaVisita.Contains(v.TrabajadorId))
                .Select(v => CalculadoraEstadoDocumento.Calcular(v.EstadoVigencia, v.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias))
                .Concat(vencimientosEmpresas.Where(v => v.EmpresaId == p.EmpresaId && tiposObligatoriosEmpresa.Contains(v.TipoDocumentoId))
                    .Select(v => CalculadoraEstadoDocumento.Calcular(v.EstadoVigencia, v.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias)))
                .ToList();
            if (trabajadorIdsDeEstaVisita.Any(id => !vencimientosTrabajadores.Any(v => v.TrabajadorId == id))
                || tiposObligatoriosEmpresa.Any(tipoId => !vencimientosEmpresas.Any(v => v.EmpresaId == p.EmpresaId && v.TipoDocumentoId == tipoId)))
                estadosDocumentales.Add(EstadoDocumento.Faltante);

            return new VisitaListaDto(
                p.Id, p.CentroId, p.CentroNombre, p.ClienteId, p.ClienteRazonSocial, p.EmpresaId, p.EmpresaRazonSocial,
                p.FechaInicio, p.FechaFin, trabajadorIdsDeEstaVisita.Count,
                DocumentacionCompleta: empresaOk && trabajadoresOk,
                p.NotificadoCliente, p.Origen,
                // Una cancelada no es urgente, aunque sus fechas lo fueran.
                NivelUrgencia: p.EstaCancelada
                    ? NivelUrgenciaVisita.Normal
                    : CalculadoraUrgenciaVisita.Calcular(
                        p.FechaInicio, p.FechaFin, hoy, parametros.HorasAvisoVisita, parametros.HorasCriticasVisita),
                CentroRequiereGestionCae: p.GestionCae != ModalidadGestionCae.SinGestionCae,
                EstaCancelada: p.EstaCancelada,
                MotivoCancelacion: p.MotivoCancelacion,
                Tramo: p.Tramo,
                AntelacionNominalHoras: p.AntelacionNominalHoras,
                AntelacionEfectivaHoras: p.AntelacionEfectivaHoras,
                Version: p.Version,
                Trabajadores: nombresTrabajadores
                    .Where(t => trabajadorIdsDeEstaVisita.Contains(t.Id))
                    .Select(t => t.NombreCompleto)
                    .ToList(),
                DocumentacionGestionadaEnUtc: p.DocumentacionGestionadaEnUtc,
                TrabajadoresListos: trabajadorIdsDeEstaVisita.Count(trabajadorId => DocumentacionOk(
                    vencimientosTrabajadores.Where(v => v.TrabajadorId == trabajadorId).Select(v => (v.EstadoVigencia, v.FechaVencimiento)))),
                PeorEstadoDocumental: estadosDocumentales.OrderBy(SeveridadEstadoDocumento.Rango).Cast<EstadoDocumento?>().FirstOrDefault(),
                HoraEstimadaAcceso: p.HoraEstimadaAcceso);
        }).ToList();

        return new ResultadoPaginado<VisitaListaDto>(elementos, total, request.Pagina, request.TamanoPagina) { RecuentosPorEstado = recuentosPorEstado, ResumenPorGrupo = resumenPorGrupo };
    }
}
