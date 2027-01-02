using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Centros;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;

/// <summary>
/// Alimenta el Command Palette (Ctrl/Cmd+K, Parte XVI PROMPT 05) — el
/// reemplazo directo de la hoja "Filtros" manual del Excel original. Cada
/// resultado enlaza a la ficha de la entidad (Trabajador 360, Centro 360)
/// cuando existe; para Empresa/Documento, que todavía no tienen una página
/// de detalle propia, enlaza al listado del módulo con el texto ya
/// cargado en el filtro (?q=).
/// </summary>
[AreaDelEncargo("BusquedaGlobal")]
public record BuscarGlobalQuery(string Termino) : IRequest<ResultadoBusquedaGlobalDto>;

public record ItemBusquedaDto(Guid Id, string Titulo, string? Subtitulo, string UrlDestino)
{
    /// <summary>
    /// Estado documental del Trabajador, solo en una búsqueda por DNI/NIE completo (el subtítulo «Coincide con el
    /// documento buscado · {empresa} · {estado}» de la maqueta). Null en cualquier otra fila.
    /// </summary>
    public EstadoTrabajadorBuscadoDto? EstadoTrabajador { get; init; }
}

/// <summary>
/// El estado del Trabajador tal y como lo pinta el listado de Trabajadores: el peor estado de sus documentos
/// registrados (<see cref="Documentos.ICalculoEstadoDocumentalService"/>), cuántos de ellos están vencidos y si le
/// falta algún documento que le exige un Centro con Asignación activa (<c>IDocumentosFaltantesService</c>). Sale de
/// <see cref="ObtenerTrabajadoresQuery"/> con su desglose: la misma regla, no una copia.
/// </summary>
public record EstadoTrabajadorBuscadoDto(EstadoDocumento? PeorEstado, int DocumentosVencidos, bool HayFaltantes);

/// <param name="Empresas">
/// Una fila por Empresa, sin importar cuántos papeles contextuales tenga
/// (Cliente empresarial, Subcontrata) — el contrato de lenguaje (ADR-011)
/// los trata como papeles dentro de una Relación Empresarial, nunca como
/// tipos de Empresa, así que no pueden ser categorías separadas del
/// buscador (P41d, 2026-09-18). <see cref="ItemBusquedaDto.Subtitulo"/>
/// lleva aquí los papeles en bruto separados por coma ("Cliente",
/// "Subcontrata"; vacío si no tiene ninguno) — la traducción a etiqueta
/// canónica ("Cliente empresarial · Subcontrata") es cosa de la capa Web,
/// igual que ya hacía para el resto de categorías.
/// </param>
public record ResultadoBusquedaGlobalDto(
    IReadOnlyList<ItemBusquedaDto> Empresas,
    IReadOnlyList<ItemBusquedaDto> Centros,
    IReadOnlyList<ItemBusquedaDto> Trabajadores,
    IReadOnlyList<ItemBusquedaDto> Documentos)
{
    /// <summary>La categoría tiene más coincidencias de las que caben en el palette («Ver más →» de la maqueta).</summary>
    public bool HayMasEmpresas => ListadoVerMasEmpresas is not null;

    /// <summary>
    /// Listado donde siguen las Empresas que no cupieron («Ver más →»): el de la primera que se quedó fuera, con el
    /// mismo criterio de destino que cada fila (clientes, subcontratas o empresas, según el alcance que la trajo).
    /// Null si cupieron todas.
    /// </summary>
    public string? ListadoVerMasEmpresas { get; init; }
    public bool HayMasCentros { get; init; }
    public bool HayMasTrabajadores { get; init; }
    public bool HayMasDocumentos { get; init; }

    public bool TieneResultados =>
        Empresas.Count > 0 || Centros.Count > 0 || Trabajadores.Count > 0 || Documentos.Count > 0;
}

public class BuscarGlobalQueryHandler(
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IDocumentosQueryContext documentosContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    IVehiculosQueryContext vehiculosContext, IProyectosQueryContext proyectosContext,
    IAlcanceDatosService alcanceDatos, ISender sender, IPoliticaNotaInterna politicaNotaInterna,
    NombresDestinatariosDocumento? nombresDestinatarios = null) : IRequestHandler<BuscarGlobalQuery, ResultadoBusquedaGlobalDto>
{
    private const int LimitePorCategoria = 5;

    public async Task<ResultadoBusquedaGlobalDto> Handle(BuscarGlobalQuery request, CancellationToken cancellationToken)
    {
        var termino = request.Termino.Trim();

        if (termino.Length < 2)
            return new ResultadoBusquedaGlobalDto([], [], [], []);

        var documento = DocumentoBuscado.Analizar(termino);
        if (documento is { EsValido: false }) return new([], [], [], []);
        var documentoPersona = documento is { Tipo: CaeManager.Domain.Common.TipoIdentificacion.Dni or CaeManager.Domain.Common.TipoIdentificacion.Nie };
        // El documento, normalizado y exacto; el texto, tal cual: acentos y mayúsculas los iguala TextoDeBusqueda.
        var terminoBuscado = documento?.Valor ?? termino;

        // Alcance de cartera en las cuatro categorías. El buscador global es una
        // superficie de LISTADO —cada resultado enlaza al listado del módulo con
        // el término ya cargado (?q=)—, no un selector de "elige de la base
        // general": la excepción documentada en IAlcanceDatosService para
        // Trabajador/Vehículo no aplica aquí. Sin esto, un Gestor CAE veía por
        // Ctrl+K razones sociales, nombres y DNI de toda la organización, aunque
        // el listado al que aterrizaba después sí estuviera acotado.
        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        var empresaIdsVisibles = await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        var subcontrataIdsVisibles = await alcanceDatos.ObtenerSubcontrataIdsVisiblesAsync(cancellationToken);
        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);

        var (empresas, listadoVerMasEmpresas) = documentoPersona ? ([], null) : await BuscarEmpresasAsync(
            terminoBuscado, clienteIdsVisibles, empresaIdsVisibles, subcontrataIdsVisibles, cancellationToken);

        // Centro y Trabajador SÍ tienen ficha propia (Centro 360, Trabajador
        // 360) — a diferencia de Empresa/Documento, que siguen enlazando al
        // listado con filtro porque no la tienen todavía.
        // Encontrar por un nombre apuntado lo revela: solo para quien puede leerlos (ObtenerAliasDeCentroQuery).
        var leeOtrosNombres = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);
        var otrosNombres = centrosContext.CentrosAlias.Where(a => leeOtrosNombres && a.Clase == ClaseAliasCentro.OtroNombre);
        var centros = await centrosContext.Centros
            .Where(c => centroIdsVisibles == null || centroIdsVisibles.Contains(c.Id))
            .Where(c => documento == null && (TextoDeBusqueda.Contiene(c.Nombre, terminoBuscado)
                || otrosNombres.Any(a => a.CentroId == c.Id && TextoDeBusqueda.Contiene(a.Texto, terminoBuscado))))
            .OrderBy(c => c.Nombre)
            .Take(LimitePorCategoria + 1)
            .Select(c => new ItemBusquedaDto(c.Id, c.Nombre, "Centro", $"/centros/{c.Id}"))
            .ToListAsync(cancellationToken);

        // Por documento, solo completo y válido, y sin proyectarlo; por texto, el nombre completo y nada más.
        var trabajadoresCoincidentes = documento is null
            ? trabajadoresContext.Trabajadores.QueCoincidenCon(terminoBuscado, conAlias: false, conDocumento: false)
            : trabajadoresContext.Trabajadores.Where(t => documentoPersona && t.Dni != null && t.Dni == terminoBuscado);
        var trabajadores = await (
                from trabajador in trabajadoresCoincidentes
                where trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(trabajador.Id)
                join empresa in empresasContext.Empresas on trabajador.EmpresaId equals empresa.Id into empresasCoincidentes
                from empresa in empresasCoincidentes.DefaultIfEmpty()
                join subcontrata in empresasContext.Empresas on trabajador.SubcontrataId equals subcontrata.Id into subcontratasCoincidentes
                from subcontrata in subcontratasCoincidentes.DefaultIfEmpty()
                orderby trabajador.Apellidos, trabajador.Nombre
                select new ItemBusquedaDto(
                    trabajador.Id,
                    trabajador.Nombre + " " + trabajador.Apellidos,
                    empresa != null ? empresa.RazonSocial : subcontrata != null ? subcontrata.RazonSocial : null,
                    $"/trabajadores/{trabajador.Id}"))
            .Take(LimitePorCategoria + 1)
            .ToListAsync(cancellationToken);

        var documentos = documento is null ? await BuscarDocumentosAsync(terminoBuscado, cancellationToken) : [];

        // Cada categoría pide una fila de más solo para saber si hay «Ver más»; esa fila nunca se devuelve.
        IReadOnlyList<ItemBusquedaDto> trabajadoresDevueltos = [.. trabajadores.Take(LimitePorCategoria)];
        if (documentoPersona)
            trabajadoresDevueltos = await ConEstadoDocumentalAsync(trabajadoresDevueltos, cancellationToken);

        return new ResultadoBusquedaGlobalDto(
            empresas, [.. centros.Take(LimitePorCategoria)], trabajadoresDevueltos, [.. documentos.Take(LimitePorCategoria)])
        {
            ListadoVerMasEmpresas = listadoVerMasEmpresas,
            HayMasCentros = centros.Count > LimitePorCategoria,
            HayMasTrabajadores = trabajadores.Count > LimitePorCategoria,
            HayMasDocumentos = documentos.Count > LimitePorCategoria,
        };
    }

    /// <summary>
    /// Estado documental de los Trabajadores que ya devolvió una búsqueda por DNI/NIE (como mucho
    /// <see cref="LimitePorCategoria"/>; en la práctica, uno). Lo calcula <see cref="ObtenerTrabajadoresQuery"/> por
    /// Id con su desglose, que vuelve a aplicar el alcance de cartera: un Trabajador fuera de la cartera no llega aquí,
    /// y si saliera de ella entre las dos consultas se queda sin estado en vez de revelarlo.
    /// </summary>
    private async Task<IReadOnlyList<ItemBusquedaDto>> ConEstadoDocumentalAsync(
        IReadOnlyList<ItemBusquedaDto> trabajadores, CancellationToken cancellationToken)
    {
        var conEstado = new List<ItemBusquedaDto>(trabajadores.Count);
        foreach (var trabajador in trabajadores)
        {
            var pagina = await sender.Send(new ObtenerTrabajadoresQuery(
                Busqueda: null, TamanoPagina: 1, ConDesgloseDocumental: true, TrabajadorId: trabajador.Id), cancellationToken);
            var fila = pagina.Elementos.FirstOrDefault(t => t.Id == trabajador.Id);
            conEstado.Add(fila is null ? trabajador : trabajador with
            {
                EstadoTrabajador = new EstadoTrabajadorBuscadoDto(
                    fila.EstadoDocumental,
                    fila.Incidencias.Count(i => i.Estado == EstadoDocumento.Vencido),
                    fila.DocumentosFaltantes.Count > 0)
            });
        }

        return conEstado;
    }

    /// <summary>
    /// Empresa (papel neutro), Cliente empresarial y Subcontrata (F3c: mismos
    /// discriminadores que <c>ObtenerClientesQuery</c>/<c>ObtenerSubcontratasQuery</c>,
    /// EsCritico/NivelServicio != null) son la MISMA tabla Empresas — antes de
    /// P41d (2026-09-18) eran tres categorías del buscador, así que una Empresa
    /// con más de un papel contextual (o simplemente visible sin discriminador)
    /// salía repetida. El contrato de lenguaje (ADR-011) ya lo decía: Cliente y
    /// Subcontrata son papeles dentro de una Relación Empresarial, no tipos de
    /// Empresa — así que aquí se consulta cada alcance por separado, EXACTAMENTE
    /// como antes (misma cartera, mismo discriminador), y se fusiona por
    /// Empresa.Id antes de aplicar el límite de categoría, para no cortar el
    /// top N a mitad de una fusión ni tener que inventar un alcance combinado
    /// nuevo que no está probado.
    ///
    /// Cada consulta de origen sigue topando en SQL (hallazgo de Codex,
    /// 2026-09-18): fusionar por Id no puede significar materializar TODAS
    /// las Empresas visibles de cada alcance antes de recortar — con acceso
    /// amplio (Administrador/DireccionCae/Consulta, alcance null) un término
    /// de dos letras traería miles de filas por debounce.
    ///
    /// El tope de cada origen NO es <see cref="LimitePorCategoria"/> sino
    /// <see cref="MargenPorOrigen"/> (segundo hallazgo de Codex, mismo día):
    /// el <c>ORDER BY RazonSocial</c> de cada consulta lo decide la
    /// colación de PostgreSQL de esa columna, y la fusión final reordena en
    /// memoria con <c>StringComparer.Ordinal</c> — dos criterios que pueden
    /// discrepar con acentos o mayúsculas. Si el tope por origen fuese
    /// exactamente <see cref="LimitePorCategoria"/>, una Empresa que la
    /// colación de PostgreSQL sitúe en la posición 6 dentro de su propio
    /// origen, pero que el orden Ordinal final sitúe entre las 5 primeras
    /// de la unión, se perdería sin llegar nunca a la fusión. Un margen
    /// generoso (10×) no lo demuestra imposible —sigue sin haber una prueba
    /// formal de que las dos colaciones no puedan discrepar en más de nueve
    /// posiciones—, pero lo hace impracticable: exigiría que más de nueve
    /// Empresas de la MISMA categoría, coincidentes con el MISMO término,
    /// cambien de orden relativo entre las dos colaciones. Hueco declarado.
    /// </summary>
    private const int MargenPorOrigen = LimitePorCategoria * 10;

    private async Task<(IReadOnlyList<ItemBusquedaDto> Empresas, string? ListadoVerMas)> BuscarEmpresasAsync(
        string terminoBuscado,
        IReadOnlyList<Guid>? clienteIdsVisibles, IReadOnlyList<Guid>? empresaIdsVisibles, IReadOnlyList<Guid>? subcontrataIdsVisibles,
        CancellationToken cancellationToken)
    {
        var esCif = DocumentoBuscado.Analizar(terminoBuscado) is { Tipo: CaeManager.Domain.Common.TipoIdentificacion.NifEmpresa, EsValido: true };
        var comoClientes = empresasContext.Empresas.Where(e => e.EsCritico != null)
            .Where(c => clienteIdsVisibles == null || clienteIdsVisibles.Contains(c.Id))
            .Where(c => esCif ? c.Cif != null && c.Cif == terminoBuscado : TextoDeBusqueda.Contiene(c.RazonSocial, terminoBuscado))
            .OrderBy(c => c.RazonSocial)
            .Take(MargenPorOrigen)
            .Select(c => new { c.Id, c.RazonSocial, Listado = "clientes" });

        var comoSubcontratas = empresasContext.Empresas.Where(e => e.NivelServicio != null)
            .Where(s => subcontrataIdsVisibles == null || subcontrataIdsVisibles.Contains(s.Id))
            .Where(s => esCif ? s.Cif != null && s.Cif == terminoBuscado : TextoDeBusqueda.Contiene(s.RazonSocial, terminoBuscado))
            .OrderBy(s => s.RazonSocial)
            .Take(MargenPorOrigen)
            .Select(s => new { s.Id, s.RazonSocial, Listado = "subcontratas" });

        var comoEmpresas = empresasContext.Empresas
            .Where(e => empresaIdsVisibles == null || empresaIdsVisibles.Contains(e.Id))
            .Where(e => esCif ? e.Cif != null && e.Cif == terminoBuscado : TextoDeBusqueda.Contiene(e.RazonSocial, terminoBuscado))
            .OrderBy(e => e.RazonSocial)
            .Take(MargenPorOrigen)
            .Select(e => new { e.Id, e.RazonSocial, Listado = "empresas" });

        // UNION ALL conserva todos los papeles de una Empresa. Cada rama recorta por su propia
        // cartera y su propio límite antes de la unión. El orden de registro se fija después.
        var porListado = await comoClientes.Concat(comoSubcontratas).Concat(comoEmpresas)
            .ToListAsync(cancellationToken);

        var papelesPorEmpresa = new Dictionary<Guid, (string RazonSocial, List<string> Papeles, string Listado)>();

        // El destino tiene que ser un listado donde la fila SEA visible: cada
        // listado (/clientes, /subcontratas, /empresas) filtra por su propio
        // alcance, y los tres pueden divergir — en particular,
        // ObtenerEmpresaIdsVisiblesAsync para un Gestor CAE deriva de las
        // CONTRATISTAS de su cartera de Clientes, no de los Clientes mismos
        // (ver IAlcanceDatosService), así que un Cliente visible por
        // clienteIdsVisibles puede no estarlo por empresaIdsVisibles.
        // Enviarlo siempre a /empresas aterrizaba en un listado vacío
        // (hallazgo de Codex, 2026-09-18). Se registra primero (y por tanto
        // gana el destino) el papel con nombre: Cliente, luego Subcontrata,
        // luego la visibilidad "sin papel" — cada uno garantizado por el
        // WHERE que ya lo trajo aquí.
        void Registrar(string? papel, string listado)
        {
            foreach (var fila in porListado.Where(f => f.Listado == listado))
            {
                if (!papelesPorEmpresa.TryGetValue(fila.Id, out var entrada))
                {
                    entrada = (fila.RazonSocial, [], listado);
                    papelesPorEmpresa[fila.Id] = entrada;
                }

                if (papel is not null && !entrada.Papeles.Contains(papel))
                    entrada.Papeles.Add(papel);
            }
        }

        Registrar("Cliente", "clientes");
        Registrar("Subcontrata", "subcontratas");
        Registrar(null, "empresas");

        var empresas = papelesPorEmpresa
            .OrderBy(kv => kv.Value.RazonSocial, StringComparer.Ordinal)
            .Take(LimitePorCategoria)
            .Select(kv => new ItemBusquedaDto(
                kv.Key, kv.Value.RazonSocial,
                kv.Value.Papeles.Count > 0 ? string.Join(",", kv.Value.Papeles) : null,
                $"/{kv.Value.Listado}?q={Uri.EscapeDataString(kv.Value.RazonSocial)}"))
            .ToList();

        // «Ver más →»: el listado de la primera Empresa que no cupo, con el mismo criterio de destino que su fila.
        var listadoVerMas = papelesPorEmpresa.Values
            .OrderBy(v => v.RazonSocial, StringComparer.Ordinal)
            .Skip(LimitePorCategoria)
            .Select(v => v.Listado)
            .FirstOrDefault();
        return (empresas, listadoVerMas);
    }

    /// <summary>
    /// Búsqueda por Tipo de Documento (ej. "Formación PRL" → todas las
    /// instancias de ese tipo, de cualquier ámbito) — mismo patrón de unión
    /// por ámbito que <c>ObtenerDocumentosQuery</c>, recortado a lo que
    /// necesita el palette (sin Acreditaciones ni paginación completa).
    /// </summary>
    private async Task<IReadOnlyList<ItemBusquedaDto>> BuscarDocumentosAsync(string terminoBuscado, CancellationToken cancellationToken)
    {
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        var empresaIdsVisibles = await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        var vehiculoIdsVisibles = await alcanceDatos.ObtenerVehiculoIdsVisiblesAsync(cancellationToken);
        var (veEspecificos, ajenos) = await alcanceDatos.RestriccionesDelListadoAsync(cancellationToken);
        var documentosLegibles = documentosContext.Documentos.Where(d => !ajenos.Contains(d.Id));

        // Un específico solo puede ser de un Trabajador o de una Empresa.
        var deTrabajador =
            from documento in documentosLegibles
            where documento.TrabajadorId != null && (veEspecificos || documento.DestinatarioTenantTceId == null)
            where trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(documento.TrabajadorId!.Value)
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            where TextoDeBusqueda.Contiene(tipoDocumento.Nombre, terminoBuscado)
            select new { documento.Id, documento.DestinatarioTenantTceId, documento.DestinatarioCentroTceId, TipoNombre = tipoDocumento.Nombre, PropietarioNombre = trabajador.Nombre + " " + trabajador.Apellidos };

        var deCliente =
            from documento in documentosLegibles
            where documento.ClienteId != null
            where clienteIdsVisibles == null || clienteIdsVisibles.Contains(documento.ClienteId!.Value)
            // Documento.ClienteId apunta a Empresas desde el repunteo de FKs de
            // F3b — el ancla sigue siendo la contraparte, no la relación (F4b
            // diferida, ADR-011 § 18.1).
            join cliente in empresasContext.Empresas on documento.ClienteId!.Value equals cliente.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            where TextoDeBusqueda.Contiene(tipoDocumento.Nombre, terminoBuscado)
            select new { documento.Id, documento.DestinatarioTenantTceId, documento.DestinatarioCentroTceId, TipoNombre = tipoDocumento.Nombre, PropietarioNombre = cliente.RazonSocial };

        var deEmpresa =
            from documento in documentosLegibles
            where documento.EmpresaId != null && (veEspecificos || documento.DestinatarioTenantTceId == null)
            where empresaIdsVisibles == null || empresaIdsVisibles.Contains(documento.EmpresaId!.Value)
            join empresa in empresasContext.Empresas on documento.EmpresaId!.Value equals empresa.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            where TextoDeBusqueda.Contiene(tipoDocumento.Nombre, terminoBuscado)
            select new { documento.Id, documento.DestinatarioTenantTceId, documento.DestinatarioCentroTceId, TipoNombre = tipoDocumento.Nombre, PropietarioNombre = empresa.RazonSocial };

        var deVehiculo =
            from documento in documentosLegibles
            where documento.VehiculoId != null
            where vehiculoIdsVisibles == null || vehiculoIdsVisibles.Contains(documento.VehiculoId!.Value)
            join vehiculo in vehiculosContext.Vehiculos on documento.VehiculoId!.Value equals vehiculo.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            where TextoDeBusqueda.Contiene(tipoDocumento.Nombre, terminoBuscado)
            select new { documento.Id, documento.DestinatarioTenantTceId, documento.DestinatarioCentroTceId, TipoNombre = tipoDocumento.Nombre, PropietarioNombre = vehiculo.Nombre + " (" + vehiculo.NumeroPlaca + ")" };

        var deProyecto =
            from documento in documentosLegibles
            where documento.ProyectoId != null
            join proyecto in proyectosContext.Proyectos on documento.ProyectoId!.Value equals proyecto.Id
            where clienteIdsVisibles == null || clienteIdsVisibles.Contains(proyecto.ClienteId)
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            where TextoDeBusqueda.Contiene(tipoDocumento.Nombre, terminoBuscado)
            select new { documento.Id, documento.DestinatarioTenantTceId, documento.DestinatarioCentroTceId, TipoNombre = tipoDocumento.Nombre, PropietarioNombre = proyecto.Nombre };

        var union = deTrabajador.Concat(deCliente).Concat(deEmpresa).Concat(deVehiculo).Concat(deProyecto);

        var filas = await union
            .OrderBy(x => x.TipoNombre)
            .Take(LimitePorCategoria + 1)
            .ToListAsync(cancellationToken);

        // Sin ficha propia: abre el listado de Documentos filtrado por el
        // propietario, que es lo que de verdad distingue una fila de otra
        // cuando varias comparten el mismo Tipo de Documento.
        var rotulos = await NombresDestinatariosDocumento.LeerAsync(
            nombresDestinatarios, filas.Any(f => f.DestinatarioTenantTceId.HasValue), cancellationToken);
        return filas
            .Select(f => new ItemBusquedaDto(f.Id, f.TipoNombre + rotulos.Sufijo(f.DestinatarioTenantTceId, f.DestinatarioCentroTceId),
                f.PropietarioNombre, $"/documentos?q={Uri.EscapeDataString(f.PropietarioNombre)}"))
            .ToList();
    }
}
