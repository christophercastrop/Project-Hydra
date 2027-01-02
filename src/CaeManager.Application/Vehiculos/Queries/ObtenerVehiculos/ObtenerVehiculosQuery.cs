using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Vehiculos.Queries.ObtenerVehiculos;

/// <summary>
/// <paramref name="EstadoDocumental"/> es el filtro de estado de la pantalla:
/// un Vehículo no tiene estado propio, se deriva del peor estado de vigencia
/// de sus Documentos (ver <see cref="ICalculoEstadoDocumentalService"/>).
///
/// <para>
/// <paramref name="ConDesgloseDocumental"/> rellena, para las filas de la página, las incidencias de
/// <see cref="VehiculoListaDto"/>. Cuesta una consulta de documentos por página, así que hay que pedirlo: lo pide
/// solo quien lo pinta (el listado de Vehículos, en su carga de página y al refrescar una fila por id). Sin
/// pedirlo, las filas llegan con las incidencias vacías.
/// </para>
/// </summary>
[AreaDelEncargo("Vehiculos")]
public record ObtenerVehiculosQuery(
    string? Busqueda, Guid? EmpresaId = null, Guid? SubcontrataId = null, int Pagina = 1, int TamanoPagina = 20,
    string? OrdenarPor = null, bool Descendente = false, string? EstadoDocumental = null,
    bool ConRecuentosPorEstado = false, Guid? VehiculoId = null, bool ConDesgloseDocumental = false)
    : IRequest<ResultadoPaginado<VehiculoListaDto>>;

public record VehiculoListaDto(
    Guid Id, string Nombre, string Modelo, string NumeroPlaca, string EmpleadorNombre,
    EstadoDocumento? EstadoDocumental = null)
{
    /// <summary>
    /// Los documentos del Vehículo que explican su <see cref="EstadoDocumental"/> y los demás que piden
    /// atención, del más grave al menos. Vacía si no hay ninguno o si la consulta no pidió el desglose.
    /// </summary>
    public IReadOnlyList<IncidenciaDocumentalDto> Incidencias { get; init; } = [];

    /// <summary>Documentos operativos del Vehículo, para la cifra «n de m» de la columna Documentación. 0 si no se pidió el desglose.</summary>
    public int DocumentosRegistrados { get; init; }

    /// <summary>De ellos, los que están al día (misma regla que <see cref="Documentos.CumplimientoDocumental"/>). 0 si no se pidió el desglose.</summary>
    public int DocumentosVigentes { get; init; }
}

public class ObtenerVehiculosQueryHandler(
    IEmpresasQueryContext empresasContext,
    IVehiculosQueryContext vehiculosContext, IAlcanceDatosService alcanceDatos,
    IDocumentosQueryContext documentosContext, IConfiguracionQueryContext configuracionContext,
    ICalculoEstadoDocumentalService calculoEstadoDocumental)
    : IRequestHandler<ObtenerVehiculosQuery, ResultadoPaginado<VehiculoListaDto>>
{
    public async Task<ResultadoPaginado<VehiculoListaDto>> Handle(
        ObtenerVehiculosQuery request, CancellationToken cancellationToken)
    {
        var consulta =
            from vehiculo in vehiculosContext.Vehiculos
            join empresa in empresasContext.Empresas on vehiculo.EmpresaId equals empresa.Id into empresasCoincidentes
            from empresa in empresasCoincidentes.DefaultIfEmpty()
            join subcontrata in empresasContext.Empresas on vehiculo.SubcontrataId equals subcontrata.Id into subcontratasCoincidentes
            from subcontrata in subcontratasCoincidentes.DefaultIfEmpty()
            select new { vehiculo, EmpleadorNombre = empresa != null ? empresa.RazonSocial : subcontrata!.RazonSocial };

        // Este es el listado (tabla /vehiculos), no el selector — se acota a
        // los de una Empresa/Subcontrata visible (ver IAlcanceDatosService).
        var vehiculoIdsVisibles = await alcanceDatos.ObtenerVehiculoIdsVisiblesAsync(cancellationToken);
        if (vehiculoIdsVisibles is not null)
            consulta = consulta.Where(x => vehiculoIdsVisibles.Contains(x.vehiculo.Id));

        // Una sola fila, para sustituirla en sitio en el listado tras editarla en la vista rápida.
        // Va después del alcance: solo estrecha.
        if (request.VehiculoId is not null)
            consulta = consulta.Where(x => x.vehiculo.Id == request.VehiculoId);

        if (!string.IsNullOrWhiteSpace(request.Busqueda))
        {
            var busqueda = request.Busqueda;
            consulta = consulta.Where(x =>
                TextoDeBusqueda.Contiene(x.vehiculo.Nombre, busqueda) ||
                TextoDeBusqueda.Contiene(x.vehiculo.Modelo, busqueda) ||
                TextoDeBusqueda.Contiene(x.vehiculo.NumeroPlaca, busqueda));
        }

        if (request.EmpresaId is not null)
            consulta = consulta.Where(x => x.vehiculo.EmpresaId == request.EmpresaId);

        if (request.SubcontrataId is not null)
            consulta = consulta.Where(x => x.vehiculo.SubcontrataId == request.SubcontrataId);

        // Filtrar u ordenar por el estado documental obliga a conocer, de cada
        // Vehículo visible, el peor estado de sus Documentos — pero ese agregado
        // (MIN de EstadoDocumentalFiltro.ClaveDeDocumento) se pide a SQL con una subconsulta
        // correlacionada en vez de materializar todos los Vehículos visibles
        // (hallazgo Módulo 8, PR #389 § 4.1), igual que ObtenerTrabajadoresQuery.
        var necesitaEstadoCompleto =
            !string.IsNullOrWhiteSpace(request.EstadoDocumental) ||
            string.Equals(request.OrdenarPor, nameof(VehiculoListaDto.EstadoDocumental), StringComparison.Ordinal) ||
            request.ConRecuentosPorEstado;

        if (necesitaEstadoCompleto)
        {
            var parametros = await configuracionContext.LeerVigenciaAsync(null, cancellationToken);
            var hoy = DiaDeNegocio.Hoy();
            var limiteRojo = hoy.AddDays(parametros.UmbralRojoDias);
            var limiteAmbar = hoy.AddDays(parametros.UmbralAmbarDias);

            var claveDeDocumento = EstadoDocumentalFiltro.ClaveDeDocumento(hoy, limiteRojo, limiteAmbar, parametros);
            var conClave =
                from x in consulta
                select new
                {
                    x.vehiculo.Id,
                    x.vehiculo.Nombre,
                    x.vehiculo.Modelo,
                    x.vehiculo.NumeroPlaca,
                    x.EmpleadorNombre,
                    // Una sola subconsulta por Vehículo: la peor clave de sus documentos (EstadoDocumentalFiltro.ClaveDeDocumento).
                    ClaveEstado = documentosContext.Documentos.Where(DocumentoOperativo.Expresion)
                        .Where(d => d.VehiculoId == x.vehiculo.Id)
                        .Select(claveDeDocumento)
                        .Min(clave => (int?)clave) ?? EstadoDocumentalFiltro.ClaveSinCaducidad
                };

            // Contar, filtrar y ordenar por la misma clave (EstadoDocumentalFiltro.ClaveOrden) garantiza que la franja de
            // estado, el filtro y el orden parten las filas igual.
            //
            // Los recuentos se toman ANTES de filtrar por estado y después de todos los demás filtros: cada
            // cifra de la franja dice cuántas filas quedarían al marcar solo ese estado.
            IReadOnlyDictionary<string, int>? recuentosPorEstado = null;
            Dictionary<int, int>? cantidadesPorClave = null;
            if (request.ConRecuentosPorEstado)
            {
                cantidadesPorClave = await conClave
                    .GroupBy(x => x.ClaveEstado)
                    .Select(grupo => new { Clave = grupo.Key, Filas = grupo.Count() })
                    .ToDictionaryAsync(grupo => grupo.Clave, grupo => grupo.Filas, cancellationToken);
                recuentosPorEstado = EstadoDocumentalFiltro.RecuentosPorEstado(cantidadesPorClave);
            }

            // Varios estados a la vez (la franja deja marcar más de uno). null: el filtro no descarta nada
            // (vacío o sin ningún valor conocido). Lista vacía: ninguna fila — «sin documentos» (este listado
            // nunca produce un estado null: sin Documentos cae en Sin caducidad) o un estado que un propietario
            // nunca tiene (Faltante, En tolerancia). Un filtro válido pero no aplicable devuelve nada, no todo.
            var clavesPedidas = EstadoDocumentalFiltro.ClavesDeOrden(request.EstadoDocumental);
            if (clavesPedidas is not null)
                conClave = conClave.Where(x => clavesPedidas.Contains(x.ClaveEstado));

            // La franja ya contó todas las claves antes del filtro: sumar las pedidas da el total sin otra pasada.
            var totalConEstado = cantidadesPorClave is not null
                ? cantidadesPorClave.Where(p => clavesPedidas is null || clavesPedidas.Contains(p.Key)).Sum(p => p.Value)
                : await conClave.CountAsync(cancellationToken);

            // Este camino se toma también solo para contar por estado (la franja lo pide siempre), así que el
            // orden no puede darse por supuesto: por estado si es la columna pedida, y si no por la misma lista
            // blanca que el camino sin estado.
            var porEstado = request.Descendente
                ? conClave.OrderByDescending(x => x.ClaveEstado)
                : conClave.OrderBy(x => x.ClaveEstado);
            var ordenaPorEstado = string.Equals(
                request.OrdenarPor, nameof(VehiculoListaDto.EstadoDocumental), StringComparison.Ordinal);
            var ordenadaConEstado = ordenaPorEstado
                ? porEstado.ThenBy(x => x.Nombre)
                : (request.OrdenarPor, request.Descendente) switch
                {
                    (nameof(VehiculoListaDto.Nombre), true) => conClave.OrderByDescending(x => x.Nombre),
                    (nameof(VehiculoListaDto.Modelo), false) => conClave.OrderBy(x => x.Modelo).ThenBy(x => x.Nombre),
                    (nameof(VehiculoListaDto.Modelo), true) => conClave.OrderByDescending(x => x.Modelo).ThenBy(x => x.Nombre),
                    (nameof(VehiculoListaDto.NumeroPlaca), false) => conClave.OrderBy(x => x.NumeroPlaca),
                    (nameof(VehiculoListaDto.NumeroPlaca), true) => conClave.OrderByDescending(x => x.NumeroPlaca),
                    (nameof(VehiculoListaDto.EmpleadorNombre), false) => conClave.OrderBy(x => x.EmpleadorNombre).ThenBy(x => x.Nombre),
                    (nameof(VehiculoListaDto.EmpleadorNombre), true) => conClave.OrderByDescending(x => x.EmpleadorNombre).ThenBy(x => x.Nombre),
                    _ => conClave.OrderBy(x => x.Nombre)
                };
            var ordenadaFinal = ordenadaConEstado.ThenBy(x => x.Id);

            var paginaConEstado = await ordenadaFinal
                .Skip((request.Pagina - 1) * request.TamanoPagina)
                .Take(request.TamanoPagina)
                .ToListAsync(cancellationToken);

            return new ResultadoPaginado<VehiculoListaDto>(
                await ConDesgloseAsync(
                    paginaConEstado.Select(x => new VehiculoListaDto(
                        x.Id, x.Nombre, x.Modelo, x.NumeroPlaca, x.EmpleadorNombre,
                        EstadoDocumentalFiltro.EstadoDeClave(x.ClaveEstado)))
                        .ToList(),
                    request, cancellationToken),
                totalConEstado, request.Pagina, request.TamanoPagina)
            {
                RecuentosPorEstado = recuentosPorEstado
            };
        }

        var total = await consulta.CountAsync(cancellationToken);

        // Lista blanca de columnas ordenables — ver ObtenerClientesQuery.
        var ordenada = (request.OrdenarPor, request.Descendente) switch
        {
            (nameof(VehiculoListaDto.Nombre), true) => consulta.OrderByDescending(x => x.vehiculo.Nombre),
            (nameof(VehiculoListaDto.Modelo), false) => consulta.OrderBy(x => x.vehiculo.Modelo).ThenBy(x => x.vehiculo.Nombre),
            (nameof(VehiculoListaDto.Modelo), true) => consulta.OrderByDescending(x => x.vehiculo.Modelo).ThenBy(x => x.vehiculo.Nombre),
            (nameof(VehiculoListaDto.NumeroPlaca), false) => consulta.OrderBy(x => x.vehiculo.NumeroPlaca),
            (nameof(VehiculoListaDto.NumeroPlaca), true) => consulta.OrderByDescending(x => x.vehiculo.NumeroPlaca),
            (nameof(VehiculoListaDto.EmpleadorNombre), false) => consulta.OrderBy(x => x.EmpleadorNombre).ThenBy(x => x.vehiculo.Nombre),
            (nameof(VehiculoListaDto.EmpleadorNombre), true) => consulta.OrderByDescending(x => x.EmpleadorNombre).ThenBy(x => x.vehiculo.Nombre),
            _ => consulta.OrderBy(x => x.vehiculo.Nombre)
        };
        // Desempate estable: sin un criterio total, PostgreSQL puede devolver
        // las filas empatadas en distinto orden entre una página y otra, y al
        // paginar en SQL eso hace que una fila aparezca dos veces o no
        // aparezca nunca. El Id no se ordena nunca por sí solo — solo cierra
        // el orden que haya elegido el usuario.
        ordenada = ordenada.ThenBy(x => x.vehiculo.Id);

        var elementos = await ordenada
            .Skip((request.Pagina - 1) * request.TamanoPagina)
            .Take(request.TamanoPagina)
            .Select(x => new VehiculoListaDto(x.vehiculo.Id, x.vehiculo.Nombre, x.vehiculo.Modelo, x.vehiculo.NumeroPlaca, x.EmpleadorNombre))
            .ToListAsync(cancellationToken);

        // Solo para los de la página: el badge de la tabla, no un filtro.
        var estados = await calculoEstadoDocumental.CalcularPeorEstadoAsync(
            AmbitoAplicacion.Vehiculo, elementos.Select(v => v.Id).ToList(), cancellationToken);

        return new ResultadoPaginado<VehiculoListaDto>(
            await ConDesgloseAsync(
                elementos.Select(v => v with { EstadoDocumental = estados.GetValueOrDefault(v.Id) }).ToList(),
                request, cancellationToken),
            total, request.Pagina, request.TamanoPagina);
    }

    /// <summary>
    /// Añade a las filas YA paginadas su desglose documental, en una sola consulta de documentos para toda la
    /// página. Las filas son las que dejaron pasar el alcance y los filtros: el desglose no añade ninguna. No
    /// toca <see cref="VehiculoListaDto.EstadoDocumental"/>: sale de los mismos documentos y la misma
    /// calculadora, así que coinciden (lo ata <c>DesgloseDocumentalDeVehiculosBajoRlsTests</c>).
    /// </summary>
    private async Task<IReadOnlyList<VehiculoListaDto>> ConDesgloseAsync(
        IReadOnlyList<VehiculoListaDto> pagina, ObtenerVehiculosQuery request, CancellationToken cancellationToken)
    {
        if (!request.ConDesgloseDocumental || pagina.Count == 0)
            return pagina;

        var desgloses = await calculoEstadoDocumental.CalcularDesgloseAsync(
            AmbitoAplicacion.Vehiculo, pagina.Select(v => v.Id).ToList(), cancellationToken);

        return pagina
            .Select(v => desgloses.TryGetValue(v.Id, out var desglose)
                ? v with { Incidencias = desglose.Incidencias, DocumentosRegistrados = desglose.DocumentosRegistrados, DocumentosVigentes = desglose.DocumentosVigentes }
                : v)
            .ToList();
    }
}
