using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.EstadoMaterializado;
using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Queries.ObtenerClientesDeEmpresa;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.EstadoMaterializado;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Empresas.Queries.ObtenerEmpresas;

/// <summary>
/// Listado de Empresas propias del Tenant propietario. Los Clientes empresariales y las Empresas
/// subcontratistas se consultan en sus listados separados; este filtro también delimita total,
/// recuentos por estado, exportación y refresco de una fila por id.
///
/// <paramref name="EstadoDocumental"/> es el filtro de estado de la pantalla:
/// una Empresa no tiene estado propio, se deriva del peor estado de vigencia
/// de sus Documentos (ver <see cref="ICalculoEstadoDocumentalService"/>) con los requisitos OBLIGATORIOS de ámbito
/// Empresa incumplidos de los Centros visibles donde opera aplicados encima
/// (<see cref="RequisitosObligatoriosIncumplidos"/> y <see cref="SeveridadEstadoDocumento.ConRequisitosObligatorios"/>: Vencido obligatorio &gt;
/// Pendiente &gt; Vencido que solo avisa &gt; Por vencer &gt; Sin confirmar &gt; Sin incidencias; decisión del 2026-10-23). Lo exigido sin la marca
/// «bloquea el acceso» no tiñe, y lo que les falta a sus Trabajadores tampoco: cada nivel pinta su contexto.
/// Ese estado se lee de <c>EstadosEntidad</c> (<see cref="ILectorEstadoMaterializado"/>) cuando el Tenant está completo y el
/// usuario alcanza todos sus Centros; si no, se calcula en lectura, con el mismo resultado.
///
/// <para>
/// <paramref name="ConDesgloseDocumental"/> rellena, para las filas de la página, las incidencias de
/// <see cref="EmpresaListaDto"/>. Cuesta una consulta de documentos por página, así que hay que pedirlo: lo pide
/// solo quien lo pinta (el listado de Empresas, en su carga de página y al refrescar una fila por id). Sin
/// pedirlo, las filas llegan con las incidencias vacías.
/// </para>
///
/// <para>
/// <paramref name="ClienteEmpresarialId"/> deja solo las Empresas que prestan servicio a ese Cliente empresarial en una
/// Relación Empresarial vigente, y <paramref name="ConClientePrincipal"/> rellena
/// <see cref="EmpresaListaDto.ClientePrincipal"/> (la agrupación «Por Cliente» de la pantalla). Las dos preguntas
/// tocan la cartera COMERCIAL de la contratista —a qué Clientes sirve—, así que solo ven lo que el usuario
/// alcanza: Empresas de su alcance de GESTIÓN (REC-153) y Clientes de su alcance de lectura. Fuera de ahí la
/// Empresa no sale con el filtro ni lleva Cliente, aunque la relación exista. <c>OrdenarPor =
/// ClientePrincipal</c> ordena por ese Cliente (sin Cliente, al final), que es lo que hace contiguos los grupos.
/// </para>
/// </summary>
[AreaDelEncargo("Empresas")]
public record ObtenerEmpresasQuery(
    string? Busqueda, int Pagina = 1, int TamanoPagina = 20,
    string? OrdenarPor = null, bool Descendente = false, string? EstadoDocumental = null,
    bool ConRecuentosPorEstado = false, Guid? EmpresaId = null, bool ConDesgloseDocumental = false,
    Guid? ClienteEmpresarialId = null, bool ConClientePrincipal = false)
    : IRequest<ResultadoPaginado<EmpresaListaDto>>;

/// <param name="CumplimientoPorcentaje">
/// % de cumplimiento agregado de la Empresa (Centro 360, Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md
/// § 0.8/0.11) — mismo cálculo que <c>ObtenerCumplimientoEmpresaQuery</c>,
/// batcheado aquí para toda la página en vez de una consulta por fila.
/// <c>null</c> cuando la Empresa no tiene actividad en ningún Centro o
/// ninguno de esos Centros tiene requisitos aplicables.
/// </param>
/// <param name="DeteccionesPendientes">
/// Número de altas y bajas de personal detectadas por IA sin resolver, agregado en lote para la página.
/// Aplica el mismo ámbito de gestión de Empresas que <c>ObtenerDeteccionesPorEmpresaQuery</c>.
/// Es nulo fuera del ámbito de gestión y cero cuando la Empresa se puede gestionar y carece de detecciones pendientes.
/// </param>
public record EmpresaListaDto(
    Guid Id, string RazonSocial, string? Cif, DateTime CreadoEnUtc,
    EstadoDocumento? EstadoDocumental = null, int? CumplimientoPorcentaje = null, int? DeteccionesPendientes = null)
{
    /// <summary>
    /// Los documentos de ámbito Empresa que explican su <see cref="EstadoDocumental"/> y los demás que piden
    /// atención, del más grave al menos. Son los mismos documentos que deciden el estado de la fila: los de la
    /// propia Empresa, no los de sus Trabajadores ni los de sus Vehículos. Vacía si no hay ninguno o si la
    /// consulta no pidió el desglose.
    /// </summary>
    public IReadOnlyList<IncidenciaDocumentalDto> Incidencias { get; init; } = [];

    /// <summary>
    /// Nombres de los Tipos de documento de ámbito Empresa que algún Centro donde opera la Empresa marca como OBLIGATORIOS
    /// («bloquea el acceso») y de los que no tiene ningún documento que valga (<see cref="RequisitosObligatoriosIncumplidos"/>,
    /// decisión del 2026-10-23). Sin repetir y por nombre. Se rellenan siempre: con un requisito obligatorio incumplido
    /// (ausente o vencido en ese Centro) <see cref="EstadoDocumental"/> ya llega como <see cref="EstadoDocumento.Faltante"/>
    /// («Pendiente»), o como Vencido si lo incumplido es un obligatorio vencido. Lo exigido sin esa marca no está aquí ni tiñe. Solo Centros visibles para el usuario.
    /// </summary>
    public IReadOnlyList<string> DocumentosFaltantes { get; init; } = [];

    /// <summary>
    /// El <see cref="EstadoDocumental"/> es <see cref="EstadoDocumento.Vencido"/> solo por un documento de la Empresa que
    /// ningún Centro visible donde opera marca obligatorio («bloquea el acceso»): es un aviso y se pinta en el tono de aviso,
    /// no en rojo (<see cref="SeveridadEstadoDocumento.EsVencidoSinBloqueo"/>, decisión del 2026-10-23). Filtra y cuenta como
    /// Vencido, y se ordena detrás de lo que va en rojo.
    /// </summary>
    public bool VencidoSinBloqueo { get; init; }

    /// <summary>
    /// El Cliente empresarial bajo el que la agrupación «Por Cliente» coloca la fila: el primero por razón social
    /// de los Clientes a los que presta servicio la Empresa (el del filtro, si lo hay) y que el usuario alcanza.
    /// Una Empresa con varios Clientes sale una sola vez, no una por Cliente. Nulo si no tiene ninguno a su
    /// alcance o si la consulta no lo pidió (<see cref="ObtenerEmpresasQuery.ConClientePrincipal"/>).
    /// </summary>
    public string? ClientePrincipal { get; init; }
}

public class ObtenerEmpresasQueryHandler(
    IEmpresasQueryContext dbContext, IAlcanceDatosService alcanceDatos,
    ICalculoEstadoDocumentalService calculoEstadoDocumental,
    IDocumentosQueryContext documentosContext, IConfiguracionQueryContext configuracionContext,
    IAsignacionesQueryContext asignacionesContext, ITrabajadoresQueryContext trabajadoresContext,
    ICalculoEstadoCentroService calculoEstadoCentro, IRequisitosObligatoriosIncumplidosService requisitosObligatorios,
    ILectorEstadoMaterializado? lectorEstado = null)
    : IRequestHandler<ObtenerEmpresasQuery, ResultadoPaginado<EmpresaListaDto>>
{
    // Sin lector (quien construye el manejador a mano, como los tests del cálculo en lectura) todo se calcula.
    private readonly ILectorEstadoMaterializado lector = lectorEstado ?? SinLectorDeEstadoMaterializado.Instancia;

    public Task<ResultadoPaginado<EmpresaListaDto>> Handle(ObtenerEmpresasQuery request, CancellationToken cancellationToken) =>
        ManejarAsync(request, permitirEstadoMaterializado: true, cancellationToken);

    /// <param name="permitirEstadoMaterializado">
    /// El estado sale de <c>EstadosEntidad</c> (<see cref="ILectorEstadoMaterializado"/>) cuando el lector puede servirlo: Tenant
    /// completo, todos los Centros alcanzados y ninguna fila que la tabla no decida. En cualquier otro caso, o si es
    /// <c>false</c>, se calcula en lectura como siempre; es el camino de referencia y el que cubre a un Tenant sin su fila de
    /// versión (relleno inicial sin hacer).
    /// </param>
    private async Task<ResultadoPaginado<EmpresaListaDto>> ManejarAsync(
        ObtenerEmpresasQuery request, bool permitirEstadoMaterializado, CancellationToken cancellationToken)
    {
        var consulta = dbContext.Empresas.Where(e => e.EsPropia);

        var empresaIdsVisibles = await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        if (empresaIdsVisibles is not null)
            consulta = consulta.Where(e => empresaIdsVisibles.Contains(e.Id));

        // Una sola fila, para sustituirla en sitio en el listado tras editarla en la vista rápida.
        // Va después del alcance: solo estrecha.
        if (request.EmpresaId is not null)
            consulta = consulta.Where(e => e.Id == request.EmpresaId);

        // Cartera comercial (Clientes a los que sirve cada Empresa): solo se consulta si se pide el filtro,
        // la agrupación o ese orden, y siempre acotada al alcance (ver ClientesAlcanzadosAsync). Sin pedirlo es
        // una consulta vacía: no cuesta nada ni se traduce a SQL.
        var ordenaPorCliente = string.Equals(
            request.OrdenarPor, nameof(EmpresaListaDto.ClientePrincipal), StringComparison.Ordinal);
        // La cartera comercial y las detecciones comparten el ámbito de gestión de Empresas. Se conserva
        // la tarea para distinguir el ámbito aún sin consultar de un resultado nulo (sin restricción).
        var ambitoGestionEmpresas = request.ClienteEmpresarialId is not null || request.ConClientePrincipal || ordenaPorCliente
            ? alcanceDatos.ObtenerEmpresaIdsParaGestionAsync(cancellationToken)
            : null;
        var clientesAlcanzados = ambitoGestionEmpresas is not null
            ? await ClientesAlcanzadosAsync(request.ClienteEmpresarialId, await ambitoGestionEmpresas, cancellationToken)
            : ClientesVigentesDeEmpresas.Todas(dbContext).Where(c => false);
        if (request.ClienteEmpresarialId is not null)
            consulta = consulta.Where(e => clientesAlcanzados.Any(c => c.EmpresaId == e.Id));

        // Razón social o CIF, como ObtenerSubcontratasQuery: el buscador de la lista promete los dos.
        if (!string.IsNullOrWhiteSpace(request.Busqueda))
        {
            var busqueda = request.Busqueda;
            consulta = consulta.Where(e => TextoDeBusqueda.Contiene(e.RazonSocial, busqueda)
                || (e.Cif != null && TextoDeBusqueda.Contiene(e.Cif, busqueda)));
        }

        // Filtrar u ordenar por el estado documental obliga a conocer, de cada
        // Empresa visible, el peor vencimiento de sus Documentos — pero ese
        // agregado (MIN por propietario) se pide a SQL con una subconsulta
        // correlacionada en vez de materializar todas las Empresas visibles
        // (hallazgo Módulo 8, PR #389 § 4.1), igual que ObtenerTrabajadoresQuery
        // y que ObtenerDocumentosQuery traduce su filtro de Estado a fechas.
        var necesitaEstadoCompleto =
            !string.IsNullOrWhiteSpace(request.EstadoDocumental) ||
            string.Equals(request.OrdenarPor, nameof(EmpresaListaDto.EstadoDocumental), StringComparison.Ordinal) ||
            request.ConRecuentosPorEstado;

        if (necesitaEstadoCompleto)
        {
            var leidoCompleto = permitirEstadoMaterializado
                ? await lector.LeerEstadoCompletoAsync(AmbitoEstadoEntidad.Empresa, consulta.Select(e => e.Id), cancellationToken)
                : null;
            var materializado = leidoCompleto is not null;
            // Los umbrales solo hacen falta cuando se calcula; el estado materializado ya los aplica.
            var parametros = materializado ? null : await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);
            var hoy = DiaDeNegocio.Hoy();
            var umbralRojo = parametros?.UmbralRojoDias ?? 0;
            var umbralAmbar = parametros?.UmbralAmbarDias ?? 0;
            var limiteRojo = hoy.AddDays(umbralRojo);
            var limiteAmbar = hoy.AddDays(umbralAmbar);
            var incumplidos = materializado
                ? RequisitosObligatoriosIncumplidos.Ninguno.PorEmpresa
                : await requisitosObligatorios.DeEmpresasAsync(consulta.Select(e => e.Id), cancellationToken);
            var idsConObligatorioVencido = incumplidos.Where(p => RequisitosObligatoriosIncumplidos.HayVencido(p.Value)).Select(p => p.Key).ToList();
            var idsConObligatorioAusente = incumplidos.Where(p => RequisitosObligatoriosIncumplidos.HayAusente(p.Value)).Select(p => p.Key).ToList();
            var claveVencidoSinBloqueo = EstadoDocumentalFiltro.ClaveVencidoSinBloqueo;
            var claveVencido = EstadoDocumentalFiltro.ClaveOrdenConFaltantes(EstadoDocumento.Vencido);
            var claveFaltante = EstadoDocumentalFiltro.ClaveOrdenConFaltantes(EstadoDocumento.Faltante);
            var claveUrgente = EstadoDocumentalFiltro.ClaveOrdenConFaltantes(EstadoDocumento.Urgente);
            var claveProximo = EstadoDocumentalFiltro.ClaveOrdenConFaltantes(EstadoDocumento.Proximo);
            var claveSinConfirmar = EstadoDocumentalFiltro.ClaveOrdenConFaltantes(EstadoDocumento.SinConfirmar);
            var claveVigente = EstadoDocumentalFiltro.ClaveOrdenConFaltantes(EstadoDocumento.Vigente);
            var claveSinCaducidad = EstadoDocumentalFiltro.ClaveOrdenConFaltantes(EstadoDocumento.SinCaducidad);

            var conFecha =
                from e in consulta
                select new
                {
                    e.Id,
                    e.RazonSocial,
                    e.Cif,
                    e.CreadoEnUtc,
                    // Solo con el orden por Cliente: sin él es un nulo constante y no entra en el SQL.
                    ClientePrincipal = ordenaPorCliente
                        ? clientesAlcanzados.Where(c => c.EmpresaId == e.Id).Min(c => c.RazonSocial)
                        : null,
                    PeorFecha = documentosContext.Documentos.Where(DocumentoOperativo.Expresion)
                        .Where(d => d.EmpresaId == e.Id)
                        .Min(d => (DateOnly?)d.FechaVencimiento),
                    // MIN ignora las fechas nulas, que son a la vez «no caduca» y «sin
                    // confirmar»: lo sin confirmar se cuenta aparte para no perderlo.
                    HaySinConfirmar = documentosContext.Documentos.Where(DocumentoOperativo.Expresion)
                        .Any(d => d.EmpresaId == e.Id && d.EstadoVigencia == EstadoVigenciaDocumento.SinConfirmar)
                };

            // La clave de estado es la misma con la que se ordena (EstadoDocumentalFiltro.ClaveOrdenConFaltantes:
            // Vencido obligatorio, Pendiente por requisito obligatorio, Vencido que solo avisa, Urgente, Próximo, Sin confirmar, Vigente, Sin caducidad),
            // escrita en línea porque tiene que traducirse a SQL. Contar y filtrar por ella garantiza que la franja de
            // estado, el filtro y el orden parten las filas igual.
            var conEstado = conFecha.Select(e => new
            {
                e.Id,
                e.RazonSocial,
                e.Cif,
                e.CreadoEnUtc,
                e.ClientePrincipal,
                e.PeorFecha,
                e.HaySinConfirmar,
                // En rojo solo lo que bloquea el acceso (SeveridadEstadoDocumento.ConRequisitosObligatorios): un obligatorio
                // vencido, luego uno que falta; un vencido que ningún Centro marca obligatorio es aviso y va detrás.
                ClaveEstado = idsConObligatorioVencido.Contains(e.Id) ? claveVencido
                    : idsConObligatorioAusente.Contains(e.Id) ? claveFaltante
                    : e.PeorFecha != null && e.PeorFecha < hoy ? claveVencidoSinBloqueo
                    : e.PeorFecha != null && e.PeorFecha <= limiteRojo ? claveUrgente
                    : e.PeorFecha != null && e.PeorFecha <= limiteAmbar ? claveProximo
                    : e.HaySinConfirmar ? claveSinConfirmar
                    : e.PeorFecha != null ? claveVigente
                    : claveSinCaducidad
            });

            // Estado materializado: la misma clave, de la fila de EstadosEntidad (leída de la caché del circuito, diseño § 13.11)
            // en vez de la fecha del peor documento y los requisitos incumplidos calculados. Vencido en ámbar solo si todos sus
            // documentos vencidos son de Tipos que ningún Centro marca obligatorios (el lector ya descartó las filas que eso no
            // decide, y las entidades sin fila). El reparto por clave llega como listas de Ids, que van a SQL como parámetros.
            if (leidoCompleto is not null)
            {
                var idsVencido = leidoCompleto.Vencido;
                var idsVencidoSinBloqueo = leidoCompleto.VencidoSinBloqueo;
                var idsFaltante = leidoCompleto.Faltante;
                var idsUrgente = leidoCompleto.Urgente;
                var idsProximo = leidoCompleto.Proximo;
                var idsSinConfirmar = leidoCompleto.SinConfirmar;
                var idsVigente = leidoCompleto.Vigente;
                conEstado = consulta.Select(e => new
                {
                    e.Id,
                    e.RazonSocial,
                    // El mismo tipo anónimo que el del cálculo, que los infiere no anulables (EF no ve el «!»).
                    Cif = e.Cif!,
                    e.CreadoEnUtc,
                    ClientePrincipal = (ordenaPorCliente
                        ? clientesAlcanzados.Where(c => c.EmpresaId == e.Id).Min(c => c.RazonSocial)
                        : null)!,
                    PeorFecha = (DateOnly?)null,
                    HaySinConfirmar = false,
                    ClaveEstado = idsVencido.Contains(e.Id) ? claveVencido
                        : idsVencidoSinBloqueo.Contains(e.Id) ? claveVencidoSinBloqueo
                        : idsFaltante.Contains(e.Id) ? claveFaltante
                        : idsUrgente.Contains(e.Id) ? claveUrgente
                        : idsProximo.Contains(e.Id) ? claveProximo
                        : idsSinConfirmar.Contains(e.Id) ? claveSinConfirmar
                        : idsVigente.Contains(e.Id) ? claveVigente
                        : claveSinCaducidad
                });
            }

            // Los recuentos se toman ANTES de filtrar por estado y después de todos los demás filtros: cada
            // cifra de la franja dice cuántas filas quedarían al marcar solo ese estado.
            IReadOnlyDictionary<string, int>? recuentosPorEstado = null;
            Dictionary<int, int>? cantidadesPorClave = null;
            if (request.ConRecuentosPorEstado)
            {
                cantidadesPorClave = await conEstado
                    .GroupBy(e => e.ClaveEstado)
                    .Select(grupo => new { Clave = grupo.Key, Filas = grupo.Count() })
                    .ToDictionaryAsync(grupo => grupo.Clave, grupo => grupo.Filas, cancellationToken);
                recuentosPorEstado = EstadoDocumentalFiltro.RecuentosPorEstado(cantidadesPorClave, incluirFaltantes: true);
            }

            // Varios estados a la vez (la franja deja marcar más de uno). null: el filtro no descarta nada
            // (vacío o sin ningún valor conocido). Lista vacía: ninguna fila — «sin documentos» (este listado
            // nunca produce un estado null: sin Documentos cae en Sin caducidad) o un estado que una Empresa
            // nunca tiene (En tolerancia). Un filtro válido pero no aplicable devuelve nada, no todo.
            var clavesPedidas = EstadoDocumentalFiltro.ClavesDeOrden(request.EstadoDocumental, incluirFaltantes: true);
            if (clavesPedidas is not null)
                conEstado = conEstado.Where(e => clavesPedidas.Contains(e.ClaveEstado));

            // Con el estado leído, la franja ya contó todas las claves antes del filtro (las listas de Ids son las mismas
            // que leerá la página): sumar las elegidas evita otro COUNT. Al calcular se conserva el COUNT de siempre.
            var totalConEstado = materializado && cantidadesPorClave is not null
                ? cantidadesPorClave.Where(p => clavesPedidas is null || clavesPedidas.Contains(p.Key)).Sum(p => p.Value)
                : await conEstado.CountAsync(cancellationToken);

            // Este camino se toma también solo para contar por estado (la franja lo pide siempre), así que el
            // orden no puede darse por supuesto: por estado si es la columna pedida, y si no por la misma lista
            // blanca que el camino sin estado.
            var porEstado = request.Descendente
                ? conEstado.OrderByDescending(e => e.ClaveEstado)
                : conEstado.OrderBy(e => e.ClaveEstado);
            var ordenaPorEstado = string.Equals(
                request.OrdenarPor, nameof(EmpresaListaDto.EstadoDocumental), StringComparison.Ordinal);
            var ordenadaConEstado = ordenaPorEstado
                ? porEstado.ThenBy(e => e.RazonSocial)
                : (request.OrdenarPor, request.Descendente) switch
                {
                    // Agrupar por Cliente: los de un mismo Cliente seguidos, las sin Cliente al final.
                    (nameof(EmpresaListaDto.ClientePrincipal), _) => conEstado
                        .OrderBy(e => e.ClientePrincipal == null).ThenBy(e => e.ClientePrincipal).ThenBy(e => e.RazonSocial),
                    (nameof(EmpresaListaDto.RazonSocial), true) => conEstado.OrderByDescending(e => e.RazonSocial),
                    (nameof(EmpresaListaDto.Cif), false) => conEstado.OrderBy(e => e.Cif),
                    (nameof(EmpresaListaDto.Cif), true) => conEstado.OrderByDescending(e => e.Cif),
                    (nameof(EmpresaListaDto.CreadoEnUtc), false) => conEstado.OrderBy(e => e.CreadoEnUtc),
                    (nameof(EmpresaListaDto.CreadoEnUtc), true) => conEstado.OrderByDescending(e => e.CreadoEnUtc),
                    _ => conEstado.OrderBy(e => e.RazonSocial)
                };
            var ordenadaFinal = ordenadaConEstado.ThenBy(e => e.Id);

            var paginaConEstado = await ordenadaFinal
                .Skip((request.Pagina - 1) * request.TamanoPagina)
                .Take(request.TamanoPagina)
                .ToListAsync(cancellationToken);

            var idsPaginaConEstado = paginaConEstado.Select(e => e.Id).ToList();
            var cumplimientoConEstado = await CalcularCumplimientoPorEmpresaAsync(idsPaginaConEstado, cancellationToken);
            var deteccionesConEstado = await ContarDeteccionesPendientesPorEmpresaAsync(
                idsPaginaConEstado, ambitoGestionEmpresas, cancellationToken);

            var leidoDeLaPagina = materializado
                ? await lector.LeerAsync(AmbitoEstadoEntidad.Empresa, idsPaginaConEstado, cancellationToken)
                : null;
            // El estado cambió entre decidir el camino y leer la página: se vuelve a empezar por el cálculo de siempre.
            if (materializado && leidoDeLaPagina is null)
                return await ManejarAsync(request, permitirEstadoMaterializado: false, cancellationToken);

            return new ResultadoPaginado<EmpresaListaDto>(
                await ConClientePrincipalAsync(
                    await ConDesgloseAsync(
                        paginaConEstado.Select(e => leidoDeLaPagina is not null
                            ? ConEstadoLeido(
                                new EmpresaListaDto(
                                    e.Id, e.RazonSocial, e.Cif, e.CreadoEnUtc, null,
                                    cumplimientoConEstado.GetValueOrDefault(e.Id),
                                    deteccionesConEstado.GetValueOrDefault(e.Id)),
                                leidoDeLaPagina[e.Id])
                            : ConIncumplidos(
                                new EmpresaListaDto(
                                    e.Id, e.RazonSocial, e.Cif, e.CreadoEnUtc,
                                    CalculoEstadoDocumentalService.PeorEstado(e.PeorFecha, e.HaySinConfirmar, hoy, parametros!.UmbralAmbarDias, parametros.UmbralRojoDias),
                                    cumplimientoConEstado.GetValueOrDefault(e.Id),
                                    deteccionesConEstado.GetValueOrDefault(e.Id)),
                                incumplidos))
                            .ToList(),
                        request, cancellationToken),
                    request, clientesAlcanzados, cancellationToken),
                totalConEstado, request.Pagina, request.TamanoPagina)
            {
                RecuentosPorEstado = recuentosPorEstado
            };
        }

        var total = await consulta.CountAsync(cancellationToken);

        // Lista blanca de columnas ordenables — ver ObtenerClientesQuery.
        var ordenada = (request.OrdenarPor, request.Descendente) switch
        {
            (nameof(EmpresaListaDto.ClientePrincipal), _) => consulta
                .OrderBy(e => clientesAlcanzados.Where(c => c.EmpresaId == e.Id).Min(c => c.RazonSocial) == null)
                .ThenBy(e => clientesAlcanzados.Where(c => c.EmpresaId == e.Id).Min(c => c.RazonSocial))
                .ThenBy(e => e.RazonSocial),
            (nameof(EmpresaListaDto.RazonSocial), true) => consulta.OrderByDescending(e => e.RazonSocial),
            (nameof(EmpresaListaDto.Cif), false) => consulta.OrderBy(e => e.Cif),
            (nameof(EmpresaListaDto.Cif), true) => consulta.OrderByDescending(e => e.Cif),
            (nameof(EmpresaListaDto.CreadoEnUtc), false) => consulta.OrderBy(e => e.CreadoEnUtc),
            (nameof(EmpresaListaDto.CreadoEnUtc), true) => consulta.OrderByDescending(e => e.CreadoEnUtc),
            _ => consulta.OrderBy(e => e.RazonSocial)
        };
        // Desempate estable: sin un criterio total, PostgreSQL puede devolver
        // las filas empatadas en distinto orden entre una página y otra, y al
        // paginar en SQL eso hace que una fila aparezca dos veces o no
        // aparezca nunca. El Id no se ordena nunca por sí solo — solo cierra
        // el orden que haya elegido el usuario.
        ordenada = ordenada.ThenBy(e => e.Id);

        var elementos = await ordenada
            .Skip((request.Pagina - 1) * request.TamanoPagina)
            .Take(request.TamanoPagina)
            .Select(e => new EmpresaListaDto(e.Id, e.RazonSocial, e.Cif, e.CreadoEnUtc))
            .ToListAsync(cancellationToken);

        // Solo para las de la página: los badges de la tabla, no un filtro.
        var idsPagina = elementos.Select(e => e.Id).ToList();
        var cumplimiento = await CalcularCumplimientoPorEmpresaAsync(idsPagina, cancellationToken);
        var detecciones = await ContarDeteccionesPendientesPorEmpresaAsync(idsPagina, ambitoGestionEmpresas, cancellationToken);

        // Estado de la página: de la tabla si el lector puede servirla; si no, calculado en lectura.
        var leido = permitirEstadoMaterializado
            ? await lector.LeerAsync(AmbitoEstadoEntidad.Empresa, idsPagina, cancellationToken)
            : null;
        IReadOnlyList<EmpresaListaDto> conEstadoDeLaPagina;
        if (leido is not null)
        {
            conEstadoDeLaPagina = elementos.Select(e => ConEstadoLeido(
                e with
                {
                    CumplimientoPorcentaje = cumplimiento.GetValueOrDefault(e.Id),
                    DeteccionesPendientes = detecciones.GetValueOrDefault(e.Id)
                },
                leido[e.Id])).ToList();
        }
        else
        {
            var estados = await calculoEstadoDocumental.CalcularPeorEstadoAsync(AmbitoAplicacion.Empresa, idsPagina, cancellationToken);
            var incumplidosPagina = idsPagina.Count == 0
                ? RequisitosObligatoriosIncumplidos.Ninguno.PorEmpresa
                : await requisitosObligatorios.DeEmpresasAsync(dbContext.Empresas.Where(e => idsPagina.Contains(e.Id)).Select(e => e.Id), cancellationToken);
            conEstadoDeLaPagina = elementos.Select(e => ConIncumplidos(
                e with
                {
                    EstadoDocumental = estados.GetValueOrDefault(e.Id),
                    CumplimientoPorcentaje = cumplimiento.GetValueOrDefault(e.Id),
                    DeteccionesPendientes = detecciones.GetValueOrDefault(e.Id)
                },
                incumplidosPagina)).ToList();
        }

        return new ResultadoPaginado<EmpresaListaDto>(
            await ConClientePrincipalAsync(
                await ConDesgloseAsync(conEstadoDeLaPagina, request, cancellationToken),
                request, clientesAlcanzados, cancellationToken),
            total, request.Pagina, request.TamanoPagina);
    }

    /// <summary>
    /// Pone en una fila el estado que lee el lector del estado materializado: lo mismo que <see cref="ConIncumplidos"/> deja en
    /// ella con el cálculo en lectura (sin documentos ni requisitos incumplidos, Sin caducidad, el valor por defecto del
    /// diccionario de estados).
    /// </summary>
    private static EmpresaListaDto ConEstadoLeido(EmpresaListaDto fila, EstadoLeido leido) =>
        fila with
        {
            EstadoDocumental = leido.Estado,
            VencidoSinBloqueo = leido.VencidoSinBloqueo,
            DocumentosFaltantes = leido.DocumentosFaltantes
        };

    /// <summary>
    /// Los Clientes empresariales que el usuario puede ver en la cartera de las Empresas que gestiona: la
    /// relación vigente Empresa→Cliente (<see cref="ClientesVigentesDeEmpresas"/>) recortada por el alcance de
    /// GESTIÓN de las Empresas (REC-153: el usuario de portal obtiene lista vacía, porque la cartera comercial
    /// de una contratista no es contenido de portal) y por el de lectura de los Clientes. Con
    /// <paramref name="clienteEmpresarialId"/>, solo ese. Es la única fuente del filtro, de la agrupación y del orden por
    /// Cliente: ninguna ve una relación que esta consulta no deje pasar.
    /// </summary>
    private async Task<IQueryable<ClienteVigenteDeEmpresa>> ClientesAlcanzadosAsync(
        Guid? clienteEmpresarialId, IReadOnlyList<Guid>? empresasGestionables, CancellationToken cancellationToken)
    {
        var clientes = ClientesVigentesDeEmpresas.Todas(dbContext);

        if (empresasGestionables is not null)
            clientes = clientes.Where(c => empresasGestionables.Contains(c.EmpresaId));

        var clientesVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        if (clientesVisibles is not null)
            clientes = clientes.Where(c => clientesVisibles.Contains(c.ClienteEmpresarialId));

        if (clienteEmpresarialId is { } id)
            clientes = clientes.Where(c => c.ClienteEmpresarialId == id);

        return clientes;
    }

    /// <summary>
    /// Rellena <see cref="EmpresaListaDto.ClientePrincipal"/> de las filas de la página con el MISMO criterio con
    /// el que <c>OrdenarPor = ClientePrincipal</c> las ordenó (el primero por razón social, calculado por la base
    /// de datos: con otra comparación un grupo podría partirse). Una consulta para toda la página.
    /// </summary>
    private async Task<IReadOnlyList<EmpresaListaDto>> ConClientePrincipalAsync(
        IReadOnlyList<EmpresaListaDto> pagina, ObtenerEmpresasQuery request,
        IQueryable<ClienteVigenteDeEmpresa> clientesAlcanzados, CancellationToken cancellationToken)
    {
        if (!request.ConClientePrincipal || pagina.Count == 0)
            return pagina;

        var ids = pagina.Select(e => e.Id).ToList();
        var principales = await clientesAlcanzados
            .Where(c => ids.Contains(c.EmpresaId))
            .GroupBy(c => c.EmpresaId)
            .Select(g => new { EmpresaId = g.Key, Principal = g.Min(c => c.RazonSocial) })
            .ToDictionaryAsync(x => x.EmpresaId, x => x.Principal, cancellationToken);

        return pagina.Select(e => e with { ClientePrincipal = principales.GetValueOrDefault(e.Id) }).ToList();
    }

    /// <summary>
    /// Añade a las filas YA paginadas su desglose documental, en una sola consulta de documentos para toda la
    /// página. Las filas son las que dejaron pasar el alcance y los filtros: el desglose no añade ninguna. No
    /// toca <see cref="EmpresaListaDto.EstadoDocumental"/>: sale de los mismos documentos (los de ámbito Empresa)
    /// y la misma calculadora, así que coinciden cuando la Empresa tiene alguno (lo ata
    /// <c>DesgloseDocumentalDeEmpresasBajoRlsTests</c>). Una Empresa sin documentos no trae desglose y conserva
    /// el estado que le dé cada camino.
    /// </summary>
    private async Task<IReadOnlyList<EmpresaListaDto>> ConDesgloseAsync(
        IReadOnlyList<EmpresaListaDto> pagina, ObtenerEmpresasQuery request, CancellationToken cancellationToken)
    {
        if (!request.ConDesgloseDocumental || pagina.Count == 0)
            return pagina;

        var desgloses = await calculoEstadoDocumental.CalcularDesgloseAsync(
            AmbitoAplicacion.Empresa, pagina.Select(e => e.Id).ToList(), cancellationToken);

        return pagina
            .Select(e => desgloses.TryGetValue(e.Id, out var desglose) ? e with { Incidencias = desglose.Incidencias } : e)
            .ToList();
    }

    /// <summary>
    /// Mismo cálculo que <c>ObtenerCumplimientoEmpresaQuery</c> pero para N Empresas de una sola vez: una consulta de
    /// actividad (los Centros donde trabajan sus Trabajadores) y una llamada a
    /// <see cref="ICalculoEstadoCentroService.ObtenerParesExigidosAsync"/> sobre la unión de Centros, en vez de repetir
    /// ambas por fila. Es el contexto <see cref="ContextoCumplimiento.Empresa"/>: solo cuentan los pares de los
    /// Trabajadores de la Empresa, no los de otras Empresas que comparten Centro con ella.
    /// </summary>
    private async Task<Dictionary<Guid, int?>> CalcularCumplimientoPorEmpresaAsync(
        IReadOnlyList<Guid> empresaIds, CancellationToken cancellationToken)
    {
        if (empresaIds.Count == 0) return new Dictionary<Guid, int?>();

        var centroIds = await (
            from asignacion in asignacionesContext.Asignaciones
            where asignacion.FechaBaja == null
            join trabajador in trabajadoresContext.Trabajadores on asignacion.TrabajadorId equals trabajador.Id
            where trabajador.EmpresaId != null && empresaIds.Contains(trabajador.EmpresaId.Value)
            select asignacion.CentroId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var pares = centroIds.Count == 0
            ? []
            : await calculoEstadoCentro.ObtenerParesExigidosAsync(centroIds, cancellationToken);
        var porEmpresa = CumplimientoDocumental.PorContexto(ContextoCumplimiento.Empresa, pares);

        return empresaIds.Distinct().ToDictionary(id => id, id => porEmpresa.GetValueOrDefault(id)?.Porcentaje);
    }

    /// <summary>
    /// Aplica a una fila los requisitos obligatorios incumplidos de la Empresa (<see cref="RequisitosObligatoriosIncumplidos"/>)
    /// con <see cref="SeveridadEstadoDocumento.ConRequisitosObligatorios"/>, la misma combinación que el estado de Trabajador:
    /// un obligatorio vencido es Vencido, uno que falta es Pendiente, y sin ninguno un vencido de sus documentos solo avisa
    /// (<see cref="EmpresaListaDto.VencidoSinBloqueo"/>). Los Tipos que faltan dan el motivo de la fila.
    /// </summary>
    private static EmpresaListaDto ConIncumplidos(
        EmpresaListaDto fila, IReadOnlyDictionary<Guid, IReadOnlyList<RequisitoObligatorioIncumplido>> incumplidos)
    {
        var deLaEmpresa = incumplidos.GetValueOrDefault(fila.Id) ?? [];
        var vencido = RequisitosObligatoriosIncumplidos.HayVencido(deLaEmpresa);
        var ausente = RequisitosObligatoriosIncumplidos.HayAusente(deLaEmpresa);
        return fila with
        {
            EstadoDocumental = SeveridadEstadoDocumento.ConRequisitosObligatorios(fila.EstadoDocumental, vencido, ausente),
            VencidoSinBloqueo = SeveridadEstadoDocumento.EsVencidoSinBloqueo(fila.EstadoDocumental, vencido, ausente),
            DocumentosFaltantes = RequisitosObligatoriosIncumplidos.NombresAusentes(deLaEmpresa)
        };
    }

    /// <summary>
    /// Cuenta en lote las detecciones pendientes y devuelve una entrada, incluso con cero, para cada
    /// Empresa de la página dentro del ámbito de gestión. Una Empresa fuera de ese ámbito queda sin entrada.
    /// Si la cartera comercial ya consultó el ámbito de gestión, reutiliza ese resultado.
    /// </summary>
    private async Task<Dictionary<Guid, int?>> ContarDeteccionesPendientesPorEmpresaAsync(
        IReadOnlyList<Guid> empresaIds, Task<IReadOnlyList<Guid>?>? ambitoGestionEmpresas, CancellationToken cancellationToken)
    {
        if (empresaIds.Count == 0) return [];

        var empresasGestionables = await (ambitoGestionEmpresas ?? alcanceDatos.ObtenerEmpresaIdsParaGestionAsync(cancellationToken));
        if (empresasGestionables is not null)
            empresaIds = empresaIds.Intersect(empresasGestionables).ToList();

        if (empresaIds.Count == 0) return [];

        var recuentos = await trabajadoresContext.DeteccionesTrabajador
            .Where(d => !d.Resuelta && empresaIds.Contains(d.EmpresaId))
            .GroupBy(d => d.EmpresaId)
            .Select(g => new { EmpresaId = g.Key, Cantidad = g.Count() })
            .ToDictionaryAsync(x => x.EmpresaId, x => x.Cantidad, cancellationToken);

        return empresaIds.ToDictionary(id => id, id => (int?)recuentos.GetValueOrDefault(id));
    }
}
