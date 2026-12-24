using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.EstadoMaterializado;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerCentros;

/// <param name="CentroId">
/// Filtro exacto por Centro (Centro 360, Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.11) — para
/// el drill-down desde el desplegable de Centros con actividad de una
/// Empresa a <c>/centros?centroId=…</c>, donde una coincidencia por texto
/// (<paramref name="Busqueda"/>) podría ser ambigua entre varios Centros con
/// nombre parecido. Se combina con el resto de filtros, aunque en la
/// práctica ya identifica una única fila.
/// </param>
/// <param name="Busqueda">
/// Texto libre: casa con el nombre del Centro, su código, la razón social del Cliente
/// empresarial o la de la Empresa (es lo que promete el buscador de /centros).
/// </param>
/// <param name="EmpresaId">Filtro exacto por la Empresa que trabaja en el Centro.</param>
/// <param name="Estados">
/// Varios estados a la vez (la franja de estado del listado deja marcar más de uno): pasa el Centro que esté en
/// cualquiera. Se suma a <c>Estado</c> si llegan los dos.
/// </param>
/// <param name="ConRecuentosPorEstado">
/// Rellena <c>ResultadoPaginado.RecuentosPorEstado</c>: Centros por estado con los demás filtros aplicados y sin el
/// de estado. Pedirlo obliga a conocer el estado de todos los Centros que pasan los filtros, no solo el de la página
/// (una lectura de <c>EstadosEntidad</c> en un Tenant completo; un cálculo por Centro en uno sin completar): solo lo
/// pide el listado, que es quien pinta la franja.
/// </param>
/// <param name="ConResumenPorGrupo">
/// Rellena <c>ResultadoPaginado.ResumenPorGrupo</c>: por cada Cliente empresarial (el grupo del listado de Centros,
/// con su Id como clave), cuántos Centros tiene y cuántos en cada estado, contando TODOS los que pasan los filtros
/// —también el de estado— y el alcance del usuario, no solo los de la página. Como los recuentos por estado,
/// obliga a conocer el estado de todos esos Centros: solo lo pide el listado, que es quien pinta los grupos.
/// </param>
/// <param name="ConIncidencias">
/// Rellena <see cref="CentroListaDto.Recuentos"/> con el detalle de las causas de cada Centro de la página. Ese detalle no
/// está guardado, así que pedirlo calcula las causas de los Centros de la página; quien solo necesita el estado y el
/// cumplimiento (la exportación a Excel) lo pone a <c>false</c> y, en un Tenant completo, no calcula nada. Con <c>false</c>
/// <c>Recuentos</c> puede venir vacío: no es un Centro sin incidencias.
/// </param>
/// <param name="BuscarPorNombresApuntados">
/// La búsqueda encuentra también por los otros nombres que apuntó el equipo, si quien busca puede leerlos. La API lo pone a
/// <c>false</c> para la Clave de Integración del Tenant: entra con rol Consulta, que sí los lee, y son notas internas.
/// </param>
[AreaDelEncargo("Centros")]
public record ObtenerCentrosQuery(
    string? Busqueda, Guid? ClienteId, EstadoCentro? Estado = null,
    string? OrdenarPor = null, bool Descendente = false, int Pagina = 1, int TamanoPagina = 20,
    Guid? CentroId = null, Guid? EmpresaId = null,
    IReadOnlyCollection<EstadoCentro>? Estados = null, bool ConRecuentosPorEstado = false,
    bool ConResumenPorGrupo = false, bool ConIncidencias = true,
    bool BuscarPorNombresApuntados = true)
    : IRequest<ResultadoPaginado<CentroListaDto>>;

/// <param name="CumplimientoPorcentaje">
/// % de cumplimiento documental de los trabajadores del centro (Centro 360,
/// Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.5) — <c>null</c> cuando no hay ningún par
/// Trabajador×TipoDocumento incluido explícitamente en ese Centro, ver <see cref="FraccionCumplimiento"/>.
/// </param>
/// <summary>
/// Una incidencia concreta del centro, con el ámbito al que pertenece. Es lo
/// que permite que la ventana de contexto de un recuento declare cuántas son
/// de Empresa y cuántas de Trabajadores (blueprint Centro 360 § 3.2,
/// DDL-031/DDL-047) en vez de dar un número desnudo.
/// </summary>
/// <param name="Estado">
/// Va explícito y no se infiere de en qué lista (Vencidas/Próximas) vive la
/// incidencia — esa lista funde Vencido y Faltante bajo "vencidas" (ver
/// Desglosar), y la tabla de documentos del bloque Empresa (Centro 360)
/// necesita el valor real para pintar el badge correcto.
/// </param>
/// <param name="OtraEmpresaId">
/// La Empresa del documento vencido cuando no es la del Centro (<see cref="CausaEstadoCentro.OtraEmpresaId"/>): el bloque
/// de la Empresa del Centro no debe enseñarlo como suyo.
/// </param>
public record IncidenciaCentroDto(
    string Descripcion, AmbitoCausa Ambito, EstadoDocumento? Estado,
    Guid? DocumentoId, Guid? TipoDocumentoId, DateOnly? FechaVencimiento, Guid? TrabajadorId = null, Guid? OtraEmpresaId = null)
{
    /// <summary>
    /// El documento sigue vigente y solo vence pronto (<see cref="EstadoDocumento.Urgente"/> o
    /// <see cref="EstadoDocumento.Proximo"/>): es el mismo reparto que <c>ObtenerCentrosQuery.Desglosar</c> hace entre
    /// «próximas» y «vencidas», y se rotula «Por vencer» en toda la aplicación. No es una incidencia.
    /// </summary>
    public bool EsPorVencer => Estado is EstadoDocumento.Urgente or EstadoDocumento.Proximo;

    /// <summary>
    /// Un agrupador (el bloque Empresa del Centro, por ejemplo) está «con incidencia» solo si alguna de sus causas no es
    /// únicamente «por vencer»: vencida, pendiente (<see cref="EstadoDocumento.Faltante"/>) o bloqueante de la plataforma
    /// (<see cref="Estado"/> en <c>null</c>). Con solo documentos por vencer el agrupador está por vencer, no con incidencia;
    /// sin causas no hay incidencia que declarar.
    /// </summary>
    public static bool HayIncidencia(IEnumerable<IncidenciaCentroDto> causas) =>
        causas.Any(c => !c.EsPorVencer);
}

/// <summary>
/// Desglose de las incidencias de un centro por causa. No lleva contadores
/// propios: se derivan de las listas, para que no puedan desincronizarse del
/// detalle que muestra la ventana de contexto.
/// </summary>
/// <param name="PendientesEnPlataforma">
/// Documentos pendientes en la plataforma CAE del Centro (sin subir o subidos sin validar; decisión del 2026-10-10). Su
/// propio grupo, nunca dentro de <paramref name="Vencidas"/> ni de <paramref name="Proximas"/>: el documento vale, lo que
/// falta es acreditarlo allí. Vacío en un Centro sin plataforma (y en el constructor de dos listas).
/// </param>
public record RecuentosCentroDto(
    IReadOnlyList<IncidenciaCentroDto> Vencidas,
    IReadOnlyList<IncidenciaCentroDto> Proximas,
    IReadOnlyList<IncidenciaCentroDto> PendientesEnPlataforma)
{
    public static readonly RecuentosCentroDto Vacio = new([], [], []);

    public RecuentosCentroDto(IReadOnlyList<IncidenciaCentroDto> vencidas, IReadOnlyList<IncidenciaCentroDto> proximas)
        : this(vencidas, proximas, []) { }

    public int TotalVencidas => Vencidas.Count;
    public int TotalProximas => Proximas.Count;
    public int TotalPendientesEnPlataforma => PendientesEnPlataforma.Count;

    /// <summary>
    /// Causas separadas dentro de <see cref="Vencidas"/> (el listado de Centros, Centro 360 y
    /// el detalle de las filas de Cliente 360 las muestran por separado; los indicadores de
    /// Cliente 360 y Subcontratas siguen leyendo el total).
    /// Son un filtro por <see cref="IncidenciaCentroDto.Estado"/>, no
    /// un reparto nuevo: cada incidencia cae en exactamente una.
    /// </summary>
    public IReadOnlyList<IncidenciaCentroDto> VencidasPorFecha =>
        Vencidas.Where(i => i.Estado == EstadoDocumento.Vencido).ToList();

    /// <summary>Documentos sin subir o sin aceptar (<see cref="EstadoDocumento.Faltante"/>, «Pendiente» en pantalla).</summary>
    public IReadOnlyList<IncidenciaCentroDto> Pendientes =>
        Vencidas.Where(i => i.Estado == EstadoDocumento.Faltante).ToList();

    /// <summary>
    /// Causas bloqueantes sin vigencia documental (rechazo en la plataforma, D-7).
    /// El Pendiente en la plataforma del Centro (decisión del 2026-10-10) tiene su propia lista,
    /// <see cref="PendientesEnPlataforma"/>: el documento vale, lo que falta es acreditarlo allí.
    /// </summary>
    public IReadOnlyList<IncidenciaCentroDto> Bloqueos =>
        Vencidas.Where(i => i.Estado is null).ToList();
}

public record CentroListaDto(
    Guid Id, string Nombre, string? CodigoCentro, Guid ClienteId, string ClienteRazonSocial,
    Guid EmpresaId, string EmpresaRazonSocial,
    EstadoCentro Estado, int? CumplimientoPorcentaje, RecuentosCentroDto Recuentos);

/// <summary>
/// El <see cref="CentroListaDto.Estado"/> y el cumplimiento salen de dos sitios, según el Tenant:
///
/// - <b>Tenant completo</b> (<see cref="ILectorEstadoCentros.TenantCompletoAsync"/>: tiene su fila en
///   <c>VersionesEstadoTenant</c> y ningún recálculo diferido sin consumir): se leen de <c>EstadosEntidad</c>, que el
///   recálculo del estado materializado rehace en la misma transacción de cada acción que cambia una entrada del
///   cálculo (diseño del estado materializado, <c>Project-Hydra-Negocio/tecnico/DISENO-ESTADO-MATERIALIZADO-2026-10-24.md</c>;
///   los huecos que ese recálculo aún no cubre, § 13.7, los cierra el cotejo nocturno). El rótulo combinado
///   se deriva de las dos columnas (<c>EstadoCentroCombinado.Derivar</c>: estado en TALVEG y estado en la Plataforma
///   CAE van separados en la tabla). Un Centro sin fila fiable (sin fila, calculada con una regla anterior o con su día
///   de cambio ya pasado) se calcula en línea, solo él.
/// - <b>Tenant sin su fila de versión</b>: ningún Centro se lee de las tablas, porque sin esa fila no se recalcula su
///   estado y lo guardado, si hay algo, puede estar viejo. Se calcula con <see cref="ICalculoEstadoCentroService"/> a
///   partir de los Documentos de la Empresa, los de cada Trabajador con Asignación activa y los RequisitosDocumentales
///   bloqueantes, como siempre.
///
/// Lo que no se guarda es el detalle de las causas (<see cref="CentroListaDto.Recuentos"/>: qué documento, de quién y
/// por qué): se calcula siempre, y solo para los Centros de la página, salvo que la consulta pida prescindir de él
/// (<c>ConIncidencias</c> falso, la exportación). Eso parte el handler en dos caminos:
///
/// - <b>Camino normal</b>: se ordena y pagina en SQL y el estado de los Centros de la página se lee (o se calcula).
/// - <b>Camino con estado</b> (filtrar por Estado, ordenar por Estado o por cumplimiento, o pedir los recuentos por
///   estado o el resumen por grupo): hace falta conocer el estado de todos los centros que pasan los filtros antes de
///   poder paginar o resumir, así que se materializa de todos ellos solo el Id, el Cliente empresarial y las columnas
///   que compara el orden pedido, y se filtra, ordena, resume y pagina en memoria; la fila entera se lee después solo
///   para los Centros de la página. En un Tenant completo, el estado y el cumplimiento de todos son una lectura de filas
///   cortas; en uno sin completar, el cumplimiento se calcula para todos solo si se ordena por él, y si no solo para la
///   página. El listado de Centros va siempre por aquí. Está acotado por el alcance del usuario y por la búsqueda.
/// </summary>
public class ObtenerCentrosQueryHandler(
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos, ICalculoEstadoCentroService calculoEstadoCentro, ILectorEstadoCentros lectorEstado,
    IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerCentrosQuery, ResultadoPaginado<CentroListaDto>>
{
    public async Task<ResultadoPaginado<CentroListaDto>> Handle(ObtenerCentrosQuery request, CancellationToken cancellationToken)
    {
        var consulta =
            from centro in centrosContext.Centros
                // F3b — ClienteId ahora repunta contra Empresas (join independiente
                // del de EmpresaId de abajo: son dos roles distintos sobre la misma tabla).
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
            join empresa in empresasContext.Empresas on centro.EmpresaId equals empresa.Id
            select new { centro, cliente, empresa };

        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (centroIdsVisibles is not null)
            consulta = consulta.Where(x => centroIdsVisibles.Contains(x.centro.Id));

        if (!string.IsNullOrWhiteSpace(request.Busqueda))
        {
            var busqueda = request.Busqueda;
            // Encontrar por un nombre apuntado lo revela: solo para quien puede leerlos (ObtenerAliasDeCentroQuery).
            var leeOtrosNombres = request.BuscarPorNombresApuntados && await politicaNotaInterna.PuedeLeerAsync(cancellationToken);
            var otrosNombres = centrosContext.CentrosAlias.Where(a => leeOtrosNombres && a.Clase == ClaseAliasCentro.OtroNombre);
            consulta = consulta.Where(x => TextoDeBusqueda.Contiene(x.centro.Nombre, busqueda)
                || otrosNombres.Any(a => a.CentroId == x.centro.Id && TextoDeBusqueda.Contiene(a.Texto, busqueda))
                || (x.centro.CodigoCentro != null && TextoDeBusqueda.Contiene(x.centro.CodigoCentro, busqueda))
                || TextoDeBusqueda.Contiene(x.cliente.RazonSocial, busqueda)
                || TextoDeBusqueda.Contiene(x.empresa.RazonSocial, busqueda));
        }

        if (request.ClienteId is not null)
            consulta = consulta.Where(x => x.centro.ClienteId == request.ClienteId);

        if (request.EmpresaId is not null)
            consulta = consulta.Where(x => x.centro.EmpresaId == request.EmpresaId);

        if (request.CentroId is not null)
            consulta = consulta.Where(x => x.centro.Id == request.CentroId);

        // El cumplimiento viaja con el estado (misma fila de EstadosEntidad en un Tenant completo; un cálculo aparte
        // en uno sin completar). Para ordenar por él hay que conocerlo de todos los centros que pasan los
        // filtros ANTES de paginar, así que toma el mismo camino que el estado.
        var estadosPedidos = (request.Estados ?? []).ToHashSet();
        if (request.Estado is { } unEstado)
            estadosPedidos.Add(unEstado);

        var necesitaEstadoCompleto =
            estadosPedidos.Count > 0 ||
            request.ConRecuentosPorEstado ||
            request.ConResumenPorGrupo ||
            string.Equals(request.OrdenarPor, nameof(CentroListaDto.Estado), StringComparison.Ordinal) ||
            string.Equals(request.OrdenarPor, nameof(CentroListaDto.CumplimientoPorcentaje), StringComparison.Ordinal);

        if (necesitaEstadoCompleto)
        {
            // De todos los Centros que pasan los filtros solo se lee lo que filtrar, contar, resumir y ordenar necesitan:
            // el Id, el Cliente empresarial (la clave del resumen por grupo) y las columnas de texto del orden pedido, que
            // son las mismas que mira OrdenarEnMemoria. Las demás valen null y no se leen. La fila entera (razones
            // sociales, código, Empresa) se lee después, solo para los Centros de la página, de la misma consulta y por
            // tanto con los mismos filtros. Se ordena en memoria y no en SQL porque el orden por estado y por
            // cumplimiento no es traducible (el estado sale de EstadosEntidad solo si la fila es fiable, y si no se
            // calcula), y porque el resto de columnas debe seguir comparándose igual que antes en las dos rutas.
            // Tipo anónimo intermedio: EF solo lee las columnas que use la proyección final de cada rama.
            var candidatos = consulta.Select(x => new
            {
                x.centro.Id,
                ClienteEmpresarialId = x.centro.ClienteId,
                x.centro.Nombre,
                x.centro.CodigoCentro,
                ClienteRazonSocial = x.cliente.RazonSocial,
                EmpresaRazonSocial = x.empresa.RazonSocial
            });
            var todas = await (request.OrdenarPor switch
            {
                nameof(CentroListaDto.CodigoCentro) => candidatos.Select(c => new ClaveDeCentro(
                    c.Id, c.ClienteEmpresarialId, null, c.CodigoCentro, null, null)),
                nameof(CentroListaDto.Nombre) or nameof(CentroListaDto.Estado) or nameof(CentroListaDto.CumplimientoPorcentaje) =>
                    candidatos.Select(c => new ClaveDeCentro(c.Id, c.ClienteEmpresarialId, c.Nombre, null, null, null)),
                nameof(CentroListaDto.EmpresaRazonSocial) => candidatos.Select(c => new ClaveDeCentro(
                    c.Id, c.ClienteEmpresarialId, c.Nombre, null, null, c.EmpresaRazonSocial)),
                _ => candidatos.Select(c => new ClaveDeCentro(
                    c.Id, c.ClienteEmpresarialId, c.Nombre, null, c.ClienteRazonSocial, null))
            }).ToListAsync(cancellationToken);

            var idsTodas = todas.Select(c => c.Id).ToList();
            // El cumplimiento de todos solo hace falta para ordenar por él: la franja y los grupos leen el estado.
            // Si no, se completa después, solo para la página (es un cálculo por Centro: no depende de qué
            // otros Centros vayan en la misma llamada). En un Tenant completo viene con el estado, de la misma fila.
            var ordenaPorCumplimiento =
                string.Equals(request.OrdenarPor, nameof(CentroListaDto.CumplimientoPorcentaje), StringComparison.Ordinal);
            var lecturas = await LeerEstadosAsync(idsTodas, ordenaPorCumplimiento, cancellationToken);
            IEnumerable<ClaveConEstado> conEstado = todas
                .Select(c => new ClaveConEstado(c, lecturas[c.Id].Estado, lecturas[c.Id].CumplimientoPorcentaje))
                .ToList();

            // Antes de filtrar por estado: cada cifra de la franja dice cuántos Centros quedarían al marcar ese
            // estado. Lleva todos los estados, también los que no tienen ninguno (0).
            IReadOnlyDictionary<string, int>? recuentosPorEstado = null;
            if (request.ConRecuentosPorEstado)
            {
                var centrosPorEstado = conEstado.GroupBy(c => c.Estado).ToDictionary(grupo => grupo.Key, grupo => grupo.Count());
                recuentosPorEstado = Enum.GetValues<EstadoCentro>()
                    .ToDictionary(estado => estado.ToString(), estado => centrosPorEstado.GetValueOrDefault(estado));
            }

            if (estadosPedidos.Count > 0)
                conEstado = conEstado.Where(c => estadosPedidos.Contains(c.Estado)).ToList();

            // Después de filtrar por estado y antes de paginar: el resumen de un grupo describe lo que se lista
            // bajo los filtros vigentes, en todas las páginas. Sale del mismo conjunto ya acotado por el alcance
            // del usuario (centroIdsVisibles) y por el Tenant (RLS): no hay consulta nueva que pueda ver más.
            IReadOnlyDictionary<string, ResumenDeGrupo>? resumenPorGrupo = null;
            if (request.ConResumenPorGrupo)
            {
                resumenPorGrupo = conEstado
                    .GroupBy(c => c.Clave.ClienteEmpresarialId)
                    .ToDictionary(
                        grupo => grupo.Key.ToString(),
                        grupo => new ResumenDeGrupo(
                            grupo.Count(),
                            grupo.GroupBy(c => c.Estado).ToDictionary(porEstado => porEstado.Key.ToString(), porEstado => porEstado.Count())));
            }

            var ordenados = OrdenarEnMemoria(conEstado, request.OrdenarPor, request.Descendente)
                .ThenBy(c => c.Clave.Id)
                .ToList();

            var idsPagina = ordenados
                .Skip((request.Pagina - 1) * request.TamanoPagina).Take(request.TamanoPagina)
                .Select(c => c.Clave.Id)
                .ToList();
            var filasPagina = idsPagina.Count == 0
                ? new Dictionary<Guid, FilaCentro>()
                : await consulta
                    .Where(x => idsPagina.Contains(x.centro.Id))
                    .Select(x => new FilaCentro(
                        x.centro.Id, x.centro.Nombre, x.centro.CodigoCentro, x.centro.ClienteId,
                        x.cliente.RazonSocial, x.centro.EmpresaId, x.empresa.RazonSocial))
                    .ToDictionaryAsync(f => f.Id, cancellationToken);

            // En el orden de la página; un Centro que desaparezca entre las dos lecturas (borrado en medio) no se pinta.
            var paginaConEstado = await CompletarPaginaAsync(
                idsPagina.Where(filasPagina.ContainsKey).Select(id => AplicarEstado(filasPagina[id], lecturas[id])).ToList(),
                lecturas, request.ConIncidencias, cancellationToken);

            return new ResultadoPaginado<CentroListaDto>(
                paginaConEstado,
                ordenados.Count,
                request.Pagina,
                request.TamanoPagina)
            {
                RecuentosPorEstado = recuentosPorEstado,
                ResumenPorGrupo = resumenPorGrupo
            };
        }

        var total = await consulta.CountAsync(cancellationToken);

        // Lista blanca de columnas ordenables: un OrdenarPor desconocido cae
        // al orden por defecto en vez de fallar o de acabar interpolado en
        // SQL. Los nombres son los de las propiedades de CentroListaDto, que
        // es lo que QuickGrid envía. Se ordena sobre las entidades del join,
        // no sobre la proyección a FilaCentro: EF Core no traduce un OrderBy
        // que llega después de un Select con constructor (a diferencia de un
        // tipo anónimo), así que la proyección va al final, tras paginar.
        var ordenada = (request.OrdenarPor, request.Descendente) switch
        {
            (nameof(CentroListaDto.Nombre), false) => consulta.OrderBy(x => x.centro.Nombre),
            (nameof(CentroListaDto.Nombre), true) => consulta.OrderByDescending(x => x.centro.Nombre),
            (nameof(CentroListaDto.CodigoCentro), false) => consulta.OrderBy(x => x.centro.CodigoCentro),
            (nameof(CentroListaDto.CodigoCentro), true) => consulta.OrderByDescending(x => x.centro.CodigoCentro),
            (nameof(CentroListaDto.ClienteRazonSocial), false) => consulta.OrderBy(x => x.cliente.RazonSocial).ThenBy(x => x.centro.Nombre),
            (nameof(CentroListaDto.ClienteRazonSocial), true) => consulta.OrderByDescending(x => x.cliente.RazonSocial).ThenBy(x => x.centro.Nombre),
            (nameof(CentroListaDto.EmpresaRazonSocial), false) => consulta.OrderBy(x => x.empresa.RazonSocial).ThenBy(x => x.centro.Nombre),
            (nameof(CentroListaDto.EmpresaRazonSocial), true) => consulta.OrderByDescending(x => x.empresa.RazonSocial).ThenBy(x => x.centro.Nombre),
            _ => consulta.OrderBy(x => x.cliente.RazonSocial).ThenBy(x => x.centro.Nombre)
        };
        // Desempate estable: sin un criterio total, PostgreSQL puede devolver
        // las filas empatadas en distinto orden entre una página y otra, y al
        // paginar en SQL eso hace que una fila aparezca dos veces o no
        // aparezca nunca. El Id no se ordena nunca por sí solo — solo cierra
        // el orden que haya elegido el usuario.
        ordenada = ordenada.ThenBy(x => x.centro.Id);

        var pagina = await ordenada
            .Skip((request.Pagina - 1) * request.TamanoPagina)
            .Take(request.TamanoPagina)
            .Select(x => new FilaCentro(
                x.centro.Id, x.centro.Nombre, x.centro.CodigoCentro, x.centro.ClienteId,
                x.cliente.RazonSocial, x.centro.EmpresaId, x.empresa.RazonSocial))
            .ToListAsync(cancellationToken);

        var lecturasPagina = await LeerEstadosAsync(
            pagina.Select(c => c.Id).ToList(), conCumplimiento: false, cancellationToken);
        var elementos = await CompletarPaginaAsync(
            pagina.Select(c => AplicarEstado(c, lecturasPagina[c.Id])).ToList(),
            lecturasPagina, request.ConIncidencias, cancellationToken);

        return new ResultadoPaginado<CentroListaDto>(elementos, total, request.Pagina, request.TamanoPagina);
    }

    /// <summary>
    /// El estado de esos Centros: de <c>EstadosEntidad</c> los que tienen fila fiable en un Tenant completo, y el cálculo
    /// de siempre para el resto (todos, si el Tenant no está completo).
    /// </summary>
    private async Task<Dictionary<Guid, LecturaDeCentro>> LeerEstadosAsync(
        IReadOnlyCollection<Guid> ids, bool conCumplimiento, CancellationToken cancellationToken)
    {
        var lecturas = new Dictionary<Guid, LecturaDeCentro>(ids.Count);
        // El lector no devuelve nada de un Tenant sin completar: todo cae al cálculo de abajo.
        foreach (var (id, leido) in await lectorEstado.LeerAsync(ids, cancellationToken))
            lecturas[id] = new LecturaDeCentro(leido.Estado, leido.Cumplimiento.Porcentaje, CumplimientoLeido: true, Calculada: false, null);

        var sinLeer = ids.Where(id => !lecturas.ContainsKey(id)).ToList();
        if (sinLeer.Count == 0)
            return lecturas;

        var calculados = await calculoEstadoCentro.CalcularAsync(sinLeer, cancellationToken);
        var cumplimiento = conCumplimiento
            ? await calculoEstadoCentro.CalcularCumplimientoAsync(sinLeer, cancellationToken)
            : null;
        foreach (var id in sinLeer)
        {
            calculados.TryGetValue(id, out var resultado);
            lecturas[id] = new LecturaDeCentro(
                resultado?.Estado ?? EstadoCentro.Vigente,
                cumplimiento is not null && cumplimiento.TryGetValue(id, out var fraccion) ? fraccion.Porcentaje : null,
                CumplimientoLeido: cumplimiento is not null, Calculada: true, resultado);
        }

        return lecturas;
    }

    /// <summary>
    /// Lo que la página necesita y no se guarda: el cumplimiento de los Centros cuyo estado se calculó sin él y, si se pide,
    /// el detalle de las causas (<see cref="CentroListaDto.Recuentos"/>) de los que no lo trajeron del cálculo. Solo para los
    /// Centros de la página: nunca para todos los que pasan los filtros.
    /// </summary>
    private async Task<List<CentroListaDto>> CompletarPaginaAsync(
        List<CentroListaDto> pagina, IReadOnlyDictionary<Guid, LecturaDeCentro> lecturas, bool conIncidencias,
        CancellationToken cancellationToken)
    {
        var sinCumplimiento = pagina.Where(c => !lecturas[c.Id].CumplimientoLeido).Select(c => c.Id).ToList();
        var cumplimiento = sinCumplimiento.Count == 0
            ? new Dictionary<Guid, FraccionCumplimiento>()
            : await calculoEstadoCentro.CalcularCumplimientoAsync(sinCumplimiento, cancellationToken);

        var sinDetalle = conIncidencias ? pagina.Where(c => !lecturas[c.Id].Calculada).Select(c => c.Id).ToList() : [];
        var detalle = sinDetalle.Count == 0
            ? new Dictionary<Guid, ResultadoEstadoCentro>()
            : await calculoEstadoCentro.CalcularAsync(sinDetalle, cancellationToken);

        return pagina
            .Select(c =>
            {
                var completo = c;
                if (!lecturas[c.Id].CumplimientoLeido)
                    completo = completo with { CumplimientoPorcentaje = cumplimiento.TryGetValue(c.Id, out var fraccion) ? fraccion.Porcentaje : null };
                if (detalle.TryGetValue(c.Id, out var causas))
                    completo = completo with { Recuentos = Desglosar(causas) };
                return completo;
            })
            .ToList();
    }

    private static CentroListaDto AplicarEstado(FilaCentro fila, LecturaDeCentro lectura) =>
        new(fila.Id, fila.Nombre, fila.CodigoCentro, fila.ClienteId, fila.ClienteRazonSocial,
            fila.EmpresaId, fila.EmpresaRazonSocial,
            lectura.Estado, lectura.CumplimientoPorcentaje,
            lectura.Detalle is null ? RecuentosCentroDto.Vacio : Desglosar(lectura.Detalle));

    /// <summary>
    /// Las causas las da el cálculo del estado del centro (<see cref="ICalculoEstadoCentroService"/>), que se hace para los
    /// Centros de la página aunque el estado salga de <c>EstadosEntidad</c>; aquí solo se agrupan por estado. No hay consulta
    /// nueva: es el mismo dato que ya viajaba, que hasta ahora la lista descartaba.
    /// "Faltante" cuenta como vencido en el total — un requisito sin documento no
    /// está al día — y el motivo de Centros lo separa por causa (ver
    /// <see cref="RecuentosCentroDto.Pendientes"/>).
    ///
    /// <para>
    /// <see cref="EstadoDocumento.Urgente"/> antes se descartaba en silencio
    /// (una causa bloqueante del Centro que no aparecía en ningún recuento ni
    /// texto — D-7 del piloto Outbound). Va con "próximas", no con "vencidas":
    /// el documento aún no venció, y estos dos buckets no son solo un tono de
    /// color — se leen literalmente como texto ("N vencido(s)", ver
    /// CentroDetalle.razor) en Centro 360. Meter Urgente en "vencidas"
    /// afirmaría una fecha vencida que no lo está (hallazgo de Codex, oleada 3
    /// sobre esta misma PR). La severidad de color de Urgente se resuelve en
    /// el badge de cada incidencia (<c>EstadoDocumentoUi.Tono</c>), no en qué
    /// bucket de conteo agregado cae.
    /// </para>
    /// <para>
    /// El rechazo en plataforma (<see cref="CalculoEstadoCentroService"/>) no
    /// tiene vigencia documental que describir — es una decisión activa de la
    /// plataforma del Cliente empresarial, no un vencimiento de fecha — así
    /// que llega con <see cref="CausaEstadoCentro.Estado"/> en <c>null</c> a
    /// propósito: forzarle un <see cref="EstadoDocumento"/> sería una
    /// clasificación documental falsa. El switch cubre ese <c>null</c> solo
    /// cuando la causa es <see cref="CausaEstadoCentro.Bloqueante"/> (el único
    /// caso real hoy) y la manda a "vencidas": es una causa roja que bloquea
    /// el acceso, aunque no describa un vencimiento. Una causa no bloqueante
    /// sin estado sería un defecto en su origen, no un caso más que enmascarar
    /// aquí.
    /// </para>
    /// <para>
    /// El documento pendiente en la plataforma (<see cref="CausaEstadoCentro.PendienteEnPlataforma"/>, decisión del
    /// 2026-10-10) va a su propio grupo, <see cref="RecuentosCentroDto.PendientesEnPlataforma"/>: no es un vencimiento ni algo por
    /// vencer, el documento vale y lo que falta es acreditarlo en la plataforma del Centro.
    /// </para>
    /// </summary>
    internal static RecuentosCentroDto Desglosar(ResultadoEstadoCentro resultado)
    {
        var vencidas = new List<IncidenciaCentroDto>();
        var proximas = new List<IncidenciaCentroDto>();
        var pendientesEnPlataforma = new List<IncidenciaCentroDto>();

        foreach (var causa in resultado.Causas)
        {
            var incidencia = new IncidenciaCentroDto(
                causa.Descripcion, causa.Ambito, causa.Estado, causa.DocumentoId, causa.TipoDocumentoId, causa.FechaVencimiento, causa.TrabajadorId,
                causa.OtraEmpresaId);
            if (causa.PendienteEnPlataforma)
            {
                pendientesEnPlataforma.Add(incidencia);
                continue;
            }

            switch (causa.Estado)
            {
                case EstadoDocumento.Vencido or EstadoDocumento.Faltante:
                    vencidas.Add(incidencia);
                    break;
                case EstadoDocumento.Urgente or EstadoDocumento.Proximo:
                    proximas.Add(incidencia);
                    break;
                case null when causa.Bloqueante:
                    vencidas.Add(incidencia);
                    break;
            }
        }

        return new RecuentosCentroDto(vencidas, proximas, pendientesEnPlataforma);
    }

    private static IOrderedEnumerable<ClaveConEstado> OrdenarEnMemoria(
        IEnumerable<ClaveConEstado> elementos, string? ordenarPor, bool descendente) =>
        (ordenarPor, descendente) switch
        {
            (nameof(CentroListaDto.Nombre), false) => elementos.OrderBy(x => x.Clave.Nombre),
            (nameof(CentroListaDto.Nombre), true) => elementos.OrderByDescending(x => x.Clave.Nombre),
            (nameof(CentroListaDto.CodigoCentro), false) => elementos.OrderBy(x => x.Clave.CodigoCentro),
            (nameof(CentroListaDto.CodigoCentro), true) => elementos.OrderByDescending(x => x.Clave.CodigoCentro),
            (nameof(CentroListaDto.ClienteRazonSocial), false) => elementos.OrderBy(x => x.Clave.ClienteRazonSocial).ThenBy(x => x.Clave.Nombre),
            (nameof(CentroListaDto.ClienteRazonSocial), true) => elementos.OrderByDescending(x => x.Clave.ClienteRazonSocial).ThenBy(x => x.Clave.Nombre),
            (nameof(CentroListaDto.EmpresaRazonSocial), false) => elementos.OrderBy(x => x.Clave.EmpresaRazonSocial).ThenBy(x => x.Clave.Nombre),
            (nameof(CentroListaDto.EmpresaRazonSocial), true) => elementos.OrderByDescending(x => x.Clave.EmpresaRazonSocial).ThenBy(x => x.Clave.Nombre),
            // La gravedad va de mejor a peor (Vigente … Pendiente, Faltante, Vencido,
            // Bloqueado; no es el valor numérico del enum), así que descendente
            // deja arriba lo que más urge — que es lo que el Gestor CAE espera
            // al ordenar por cumplimiento.
            (nameof(CentroListaDto.Estado), false) => elementos.OrderBy(x => CalculadoraEstadoCentro.Gravedad(x.Estado)).ThenBy(x => x.Clave.Nombre),
            (nameof(CentroListaDto.Estado), true) => elementos.OrderByDescending(x => CalculadoraEstadoCentro.Gravedad(x.Estado)).ThenBy(x => x.Clave.Nombre),
            // Orden por cumplimiento (blueprint § 3.1, DDL-036): existe para
            // atacar los peores centros SIN depender de que haya una visita
            // próxima. Ascendente deja arriba el porcentaje más bajo, que es lo
            // que el gestor busca al pedir este orden.
            //
            // "Sin requisitos" (Porcentaje null) va SIEMPRE al final, en los dos
            // sentidos: un centro que no exige nada no es ni el mejor ni el peor
            // cumplidor — no participa de la comparación, y colarlo en un
            // extremo lo presentaría como un 0% o un 100% que no existe.
            (nameof(CentroListaDto.CumplimientoPorcentaje), false) =>
                elementos.OrderBy(x => x.CumplimientoPorcentaje is null)
                    .ThenBy(x => x.CumplimientoPorcentaje)
                    .ThenBy(x => x.Clave.Nombre),
            (nameof(CentroListaDto.CumplimientoPorcentaje), true) =>
                elementos.OrderBy(x => x.CumplimientoPorcentaje is null)
                    .ThenByDescending(x => x.CumplimientoPorcentaje)
                    .ThenBy(x => x.Clave.Nombre),
            _ => elementos.OrderBy(x => x.Clave.ClienteRazonSocial).ThenBy(x => x.Clave.Nombre)
        };

    /// <summary>
    /// El estado de un Centro y de dónde salió. <c>CumplimientoLeido</c>: el porcentaje es el definitivo (viene de la fila
    /// guardada o se calculó); si no, falta y la página lo completa. <c>Calculada</c>: pasó por
    /// <see cref="ICalculoEstadoCentroService"/>, así que su detalle de causas (<c>Detalle</c>, que puede ser nulo si el
    /// cálculo no devolvió nada de él) ya está resuelto y no hay que calcularlo otra vez.
    /// </summary>
    private sealed record LecturaDeCentro(
        EstadoCentro Estado, int? CumplimientoPorcentaje, bool CumplimientoLeido, bool Calculada, ResultadoEstadoCentro? Detalle);

    private record FilaCentro(
        Guid Id, string Nombre, string? CodigoCentro, Guid ClienteId, string ClienteRazonSocial,
        Guid EmpresaId, string EmpresaRazonSocial);

    /// <summary>
    /// Lo que el camino con estado lee de cada Centro que pasa los filtros: el Id, el Cliente empresarial (la clave del
    /// resumen por grupo) y solo las columnas de texto que el orden pedido compara; las demás llegan a <c>null</c> sin
    /// leerse. Ver la proyección en <c>Handle</c>, que tiene que ir a la par con <see cref="OrdenarEnMemoria"/>.
    /// </summary>
    private sealed record ClaveDeCentro(
        Guid Id, Guid ClienteEmpresarialId, string? Nombre, string? CodigoCentro, string? ClienteRazonSocial, string? EmpresaRazonSocial);

    private sealed record ClaveConEstado(ClaveDeCentro Clave, EstadoCentro Estado, int? CumplimientoPorcentaje);
}
