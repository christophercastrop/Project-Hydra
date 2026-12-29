using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Informes;

/// <param name="Desde">Primer día de negocio (hora peninsular) de la entrada, incluido.</param>
/// <param name="Hasta">Último día de negocio de la entrada, incluido.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerInformePermanenciaQuery(
    DateOnly Desde, DateOnly Hasta, Guid? CentroId = null, Guid? EmpresaContratistaId = null)
    : IRequest<InformePermanenciaDto>;

/// <summary>
/// Resumen de permanencia de un Trabajador, una Empresa contratista o un Centro. <paramref name="Id"/> es nulo por Trabajador
/// (minimización: la bitácora tampoco lo expone). <paramref name="Frecuencia"/> es <paramref name="Dias"/> entre los días
/// laborables del rango, o nulo si el rango no tiene ninguno.
/// </summary>
public sealed record ResumenPermanenciaDto(
    Guid? Id, string? Nombre, int Dias, decimal? Frecuencia, TimeSpan Permanencia, int Ingresos, int IngresosSinSalida)
{
    /// <summary>
    /// Centros distintos con algún ingreso del grupo (AF-11a+). Cuenta también los ingresos sin salida: el Trabajador entró allí,
    /// aunque ese ingreso no sume días ni horas. Por Centro es siempre 1.
    /// </summary>
    public int CentrosVisitados { get; init; }

    /// <summary>
    /// Trabajadores distintos (Tenant TEC y Trabajador de origen) con algún ingreso del grupo (AF-11a+), también sin salida. Por
    /// Trabajador es siempre 1; el Id no sale (minimización).
    /// </summary>
    public int Trabajadores { get; init; }

    /// <summary>
    /// Horas medias por jornada (AF-11a+): <see cref="Permanencia"/> entre <see cref="Dias"/>. Solo existe por Trabajador: en una
    /// Empresa contratista o en un Centro, el cociente sumaría las horas de varios Trabajadores el mismo día y no sería la media
    /// de nadie (decisión del módulo del 2026-11-23), así que ahí es nulo. Nulo también sin ningún día con salida.
    /// </summary>
    public TimeSpan? MediaPorJornada { get; init; }

    /// <summary>
    /// Solo en la fila de un Trabajador cuyo nombre lleva también otra fila: sus Empresas contratistas y sus Centros en el
    /// informe, para saber de quién son las horas sin exponer su Id (minimización). Si eso tampoco los distingue, también las
    /// últimas cifras de su documento.
    /// </summary>
    public ProcedenciaPermanenciaDto? Procedencia { get; init; }
}

/// <summary>De dónde salen los ingresos de un Trabajador. Un nombre nulo es el de una Empresa contratista o un Centro no visible.</summary>
public sealed record ProcedenciaPermanenciaDto(IReadOnlyList<string?> EmpresasContratistas, IReadOnlyList<string?> Centros)
{
    /// <summary>
    /// Las tres últimas cifras del documento de identidad, solo si otra fila coincide en nombre, Empresas contratistas y Centros
    /// tal como se leen (decisión de Chris del 2026-12-26): dos Empresas contratistas que no se pueden nombrar cuentan como iguales. Nulo en las demás y si la credencial no guarda un documento del que sacarlas.
    /// </summary>
    public string? UltimasCifrasDocumento { get; init; }
}

/// <summary>
/// Contadores del universo entero del informe (AF-11a+): los distintos de cada eje, que la suma de las filas de un eje no da
/// (un Trabajador en dos Centros cuenta una vez aquí y dos sumando <see cref="ResumenPermanenciaDto.Trabajadores"/> por Centro).
/// Trabajadores, Empresas contratistas y Centros cuentan también los ingresos sin salida; <paramref name="Ingresos"/> y
/// <paramref name="Permanencia"/>, como en las filas, solo los que tienen salida.
/// </summary>
public sealed record TotalesPermanenciaDto(
    int Trabajadores, int EmpresasContratistas, int Centros, int Ingresos, int IngresosSinSalida, TimeSpan Permanencia)
{
    public static TotalesPermanenciaDto Cero { get; } = new(0, 0, 0, 0, 0, TimeSpan.Zero);
}

/// <param name="Desde">Primer día efectivo del informe: el pedido, salvo que el rango pasara de <see cref="ObtenerInformePermanenciaQueryHandler.DiasMaximos"/>.</param>
/// <param name="Hasta">Último día efectivo del informe.</param>
/// <param name="DiasLaborables">Días de lunes a viernes del rango, sin descontar festivos.</param>
public sealed record InformePermanenciaDto(
    DateOnly Desde, DateOnly Hasta, int DiasLaborables,
    IReadOnlyList<ResumenPermanenciaDto> PorTrabajador,
    IReadOnlyList<ResumenPermanenciaDto> PorEmpresaContratista,
    IReadOnlyList<ResumenPermanenciaDto> PorCentro)
{
    /// <summary>Los distintos de cada eje sobre todo el universo del informe (AF-11a+).</summary>
    public TotalesPermanenciaDto Totales { get; init; } = TotalesPermanenciaDto.Cero;

    public static InformePermanenciaDto Vacio(DateOnly desde, DateOnly hasta) => new(desde, hasta, 0, [], [], []);
}

/// <summary>
/// Informe de permanencia del Tenant TCE (AF-11, tarjeta 43): por Trabajador, por Empresa contratista y por Centro, días,
/// frecuencia y horas (tarjeta 43, aceptada en DECISION_LOG, 2026-11-24, «Tanda de decisiones pendientes»). El universo es exactamente el de la
/// bitácora (<see cref="ObtenerBitacoraIngresosQueryHandler.UniversoVisibleAsync"/>): mismo emparejado de entrada y salida,
/// mismos filtros y misma Asignación de Cartera, con <see cref="CapacidadInbound.LeerInbound"/> (el rol de control de acceso no
/// la tiene). Sin la capacidad, el informe sale vacío.
///
/// <para>
/// <b>Definiciones.</b> Solo cuentan los ingresos con salida: los «Sin salida» no suman días ni horas y se anotan aparte
/// (<see cref="ResumenPermanenciaDto.IngresosSinSalida"/>). Un ingreso pertenece al día de negocio (hora peninsular) de su
/// <b>entrada</b>, como en el filtro de fechas de la bitácora: una permanencia que cruza la medianoche cuenta un día y todas sus
/// horas. <i>Días</i> son los días distintos con algún ingreso del grupo (no jornadas por Trabajador), y <i>horas</i> la suma de
/// salida menos entrada de sus ingresos. <i>Frecuencia</i> es días entre los días laborables del rango; un día con presencia en
/// fin de semana suma a los días pero no a los laborables, así que la frecuencia puede pasar de 1.
/// </para>
///
/// <para>
/// <b>AF-11a+.</b> Cada fila añade Centros visitados, Trabajadores distintos y, solo por Trabajador, la media por jornada
/// (permanencia entre días); y el informe, los <see cref="InformePermanenciaDto.Totales"/> de cada eje. Los Centros y los
/// Trabajadores cuentan también los ingresos sin salida (la presencia ocurrió); los días y las horas, no.
/// </para>
/// </summary>
public class ObtenerInformePermanenciaQueryHandler(
    IBitacoraAccesoQueryContext bitacora,
    IContratosAccesoQueryContext contratos,
    ICentrosQueryContext centros,
    IEmpresasQueryContext empresas,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService usuario)
    : IRequestHandler<ObtenerInformePermanenciaQuery, InformePermanenciaDto>
{
    /// <summary>
    /// Tope del rango en días (un año bisiesto). Si se pasa, se recorta por el inicio.
    /// </summary>
    public const int DiasMaximos = 366;

    public async Task<InformePermanenciaDto> Handle(ObtenerInformePermanenciaQuery request, CancellationToken cancellationToken)
    {
        // El rango efectivo es puro: se calcula antes de la puerta para que la denegación diga el mismo rango que diría el informe.
        var (desde, hasta) = (request.Desde, request.Hasta);
        if (hasta >= desde && hasta.DayNumber - desde.DayNumber >= DiasMaximos)
            desde = DateOnly.FromDayNumber(hasta.DayNumber - DiasMaximos + 1);

        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken) || hasta < desde)
            return InformePermanenciaDto.Vacio(desde, hasta);

        return await contratos.EnInstantaneaDeLecturaAsync(
            ct => ResumirAsync(request, desde, hasta, ct), cancellationToken);
    }

    private async Task<InformePermanenciaDto> ResumirAsync(
        ObtenerInformePermanenciaQuery request, DateOnly desde, DateOnly hasta, CancellationToken cancellationToken)
    {
        // Cada intento vuelve a leer la Asignación de Cartera en la misma instantánea que los ingresos.
        (alcanceDatos as IInvalidadorAlcance)?.Invalidar();
        var consulta = new ObtenerBitacoraIngresosQuery(
            request.CentroId, request.EmpresaContratistaId, Desde: desde, Hasta: hasta, ConRecuentos: false);
        var (universo, _) = await ObtenerBitacoraIngresosQueryHandler.UniversoVisibleAsync(
            bitacora, contratos, centros, empresas, alcanceDatos, usuario, consulta, cancellationToken);
        var trabajadores = new Dictionary<(Guid Tenant, Guid Trabajador), Grupo>();
        var empresasContratistas = new Dictionary<Guid, Grupo>();
        var porCentro = new Dictionary<Guid, Grupo>();
        var laborables = DiasLaborables(desde, hasta);
        var conSalida = 0;
        var sinSalida = 0;
        var permanencia = TimeSpan.Zero;

        await foreach (var ingreso in ObtenerBitacoraIngresosQueryHandler.LeerPorLotesAsync(SinMedioDeSalida(universo), cancellationToken))
        {
            var trabajador = (ingreso.TenantOrigenId, ingreso.TrabajadorOrigenId);
            DateOnly? dia = null;
            var duracion = TimeSpan.Zero;
            if (ingreso.SalidaUtc is { } salida)
            {
                dia = DiaDeNegocio.De(ingreso.EntradaUtc);
                duracion = salida - ingreso.EntradaUtc;
                conSalida++;
                permanencia += duracion;
            }
            else
                sinSalida++;

            Acumular(trabajadores, trabajador, null, ingreso.Trabajador);
            Acumular(empresasContratistas, ingreso.EmpresaContratistaId, ingreso.EmpresaContratistaId, ingreso.EmpresaContratista);
            Acumular(porCentro, ingreso.CentroId, ingreso.CentroId, ingreso.Centro);

            void Acumular<T>(Dictionary<T, Grupo> grupos, T clave, Guid? id, string? nombre) where T : notnull
            {
                if (!grupos.TryGetValue(clave, out var grupo))
                    grupos.Add(clave, grupo = new Grupo(id));
                grupo.Agregar(ingreso, nombre, dia, duracion);
            }
        }

        // El Id desempata el cursor, pero no decide el nombre. MaxBy tomaba la primera coincidencia
        // del universo original. Solo hay que consultarla si en ese instante se registraron nombres distintos.
        foreach (var (clave, grupo) in trabajadores)
            await grupo.ResolverEmpateAsync(universo, clave.Tenant, clave.Trabajador, cancellationToken);

        return new InformePermanenciaDto(desde, hasta, laborables,
            await ResumirTrabajadoresAsync(trabajadores.Values, laborables, cancellationToken), Resumir(empresasContratistas.Values, laborables),
            Resumir(porCentro.Values, laborables))
        {
            Totales = new(trabajadores.Count, empresasContratistas.Count, porCentro.Count, conSalida, sinSalida, permanencia),
        };
    }

    // El informe lee todos los ingresos del periodo y no dice cómo se registró la salida: sin esa columna, cada fila busca su
    // salida una sola vez.
    private static IQueryable<IngresoBitacoraDto> SinMedioDeSalida(IQueryable<IngresoBitacoraDto> universo) =>
        universo.Select(i => new IngresoBitacoraDto
        {
            EntradaId = i.EntradaId,
            EntradaUtc = i.EntradaUtc,
            SalidaUtc = i.SalidaUtc,
            Trabajador = i.Trabajador,
            TenantOrigenId = i.TenantOrigenId,
            TrabajadorOrigenId = i.TrabajadorOrigenId,
            CredencialId = i.CredencialId,
            EmpresaContratistaId = i.EmpresaContratistaId,
            EmpresaContratista = i.EmpresaContratista,
            CentroId = i.CentroId,
            Centro = i.Centro,
        });

    private sealed class Grupo(Guid? id)
    {
        private readonly HashSet<DateOnly> dias = [];
        private readonly Dictionary<Guid, string?> centrosVisitados = [];
        private readonly Dictionary<Guid, string?> empresasContratistas = [];
        private readonly HashSet<(Guid Tenant, Guid Trabajador)> trabajadores = [];
        private DateTime? ultimaEntrada;
        private string? nombre;
        private bool empateDeNombres;
        private Guid credencialId;
        private TimeSpan permanencia;
        private int conSalida;
        private int sinSalida;

        public void Agregar(IngresoBitacoraDto ingreso, string? nombreActual, DateOnly? dia, TimeSpan duracion)
        {
            var entrada = ingreso.EntradaUtc;
            if (ultimaEntrada is null || entrada > ultimaEntrada)
            {
                ultimaEntrada = entrada;
                nombre = nombreActual;
                credencialId = ingreso.CredencialId;
                empateDeNombres = false;
            }
            else if (entrada == ultimaEntrada && nombre != nombreActual)
                empateDeNombres = true;
            centrosVisitados[ingreso.CentroId] = ingreso.Centro;
            empresasContratistas[ingreso.EmpresaContratistaId] = ingreso.EmpresaContratista;
            trabajadores.Add((ingreso.TenantOrigenId, ingreso.TrabajadorOrigenId));
            if (dia is { } fecha)
            {
                dias.Add(fecha);
                conSalida++;
                permanencia += duracion;
            }
            else
                sinSalida++;
        }

        public async Task ResolverEmpateAsync(IQueryable<IngresoBitacoraDto> universo, Guid tenant, Guid trabajador,
            CancellationToken cancellationToken)
        {
            if (empateDeNombres && ultimaEntrada is { } fecha)
                nombre = await universo.Where(i => i.EntradaUtc == fecha && i.TenantOrigenId == tenant
                        && i.TrabajadorOrigenId == trabajador)
                    .Select(i => i.Trabajador).FirstAsync(cancellationToken);
        }

        public string? Nombre => nombre;

        /// <summary>La credencial de su último ingreso en el informe.</summary>
        public Guid CredencialId => credencialId;

        public ProcedenciaPermanenciaDto Procedencia => new(Nombres(empresasContratistas), Nombres(centrosVisitados));

        private static List<string?> Nombres(Dictionary<Guid, string?> porId) =>
            porId.Values.OrderBy(n => n ?? string.Empty, StringComparer.InvariantCultureIgnoreCase).ToList();

        public ResumenPermanenciaDto Resumen(int laborables) =>
            new(id, nombre, dias.Count, CalcularFrecuencia(dias.Count, laborables), permanencia, conSalida, sinSalida)
            {
                CentrosVisitados = centrosVisitados.Count,
                Trabajadores = trabajadores.Count,
                MediaPorJornada = id is null ? CalcularMediaPorJornada(permanencia, dias.Count) : null,
            };
    }

    /// <summary>Horas medias por jornada: permanencia entre días con salida; nula sin ningún día.</summary>
    internal static TimeSpan? CalcularMediaPorJornada(TimeSpan permanencia, int dias) =>
        dias > 0 ? permanencia / dias : null;

    /// <summary>Lunes a viernes, sin descontar festivos (el criterio de <c>CalculosCuadro.DiasLaborables</c>).</summary>
    internal static int DiasLaborables(DateOnly desde, DateOnly hasta)
    {
        var total = 0;
        for (var dia = desde.DayNumber; dia <= hasta.DayNumber; dia++)
            if (DateOnly.FromDayNumber(dia).DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday)
                total++;
        return total;
    }

    // Interpretación (a) de la tarjeta 43, aceptada (DECISION_LOG, 2026-11-24, «Tanda de decisiones pendientes»): días laborables del rango; aquí, de lunes a viernes sin descontar festivos
    /// <summary>
    /// Frecuencia de un grupo: días con presencia entre días laborables del rango; nula si el rango no tiene laborables. Un día
    /// con presencia en fin de semana suma al numerador y no al denominador, así que puede pasar de 1.
    /// </summary>
    internal static decimal? CalcularFrecuencia(int diasConPresencia, int diasLaborables) =>
        diasLaborables > 0 ? (decimal)diasConPresencia / diasLaborables : null;

    // Dos Trabajadores con el mismo nombre no se distinguen por él: sus filas dicen además de dónde salen sus ingresos.
    // Si coincide también la procedencia, y solo entonces, se leen sus documentos para decir las últimas cifras.
    private async Task<List<ResumenPermanenciaDto>> ResumirTrabajadoresAsync(
        IReadOnlyCollection<Grupo> grupos, int laborables, CancellationToken cancellationToken)
    {
        var repetidos = grupos.Where(g => g.Nombre is not null)
            .GroupBy(g => g.Nombre!.Trim(), StringComparer.InvariantCultureIgnoreCase)
            .Where(g => g.Count() > 1).SelectMany(g => g).ToDictionary(g => g, g => g.Procedencia);
        var indistinguibles = repetidos.GroupBy(par => ClaveVisible(par.Key.Nombre!, par.Value), StringComparer.InvariantCultureIgnoreCase)
            .Where(g => g.Count() > 1).SelectMany(g => g.Select(par => par.Key)).ToHashSet();
        var cifras = new Dictionary<Guid, string?>();
        if (indistinguibles.Count > 0)
        {
            var credenciales = indistinguibles.Select(g => g.CredencialId).Distinct().ToArray();
            cifras = (await bitacora.DocumentosDeCredencial(credenciales).ToListAsync(cancellationToken))
                .ToDictionary(d => d.CredencialId, d => UltimasCifras(d.DocumentoIdentidad));
        }

        return Ordenar(grupos.Select(g => g.Resumen(laborables) with
        {
            Procedencia = !repetidos.TryGetValue(g, out var procedencia) ? null
                : indistinguibles.Contains(g)
                    ? procedencia with { UltimasCifrasDocumento = cifras.GetValueOrDefault(g.CredencialId) }
                    : procedencia,
        }));
    }

    // Lo que se lee en la fila: dos Empresas contratistas o dos Centros con el mismo nombre no distinguen a nadie.
    private static string ClaveVisible(string nombre, ProcedenciaPermanenciaDto procedencia) =>
        string.Join('\n', [nombre.Trim(), "·", .. procedencia.EmpresasContratistas.Distinct(), "·", .. procedencia.Centros.Distinct()]);

    /// <summary>Las tres últimas cifras, sin letras ni signos; nulo si el documento no tiene más de tres: saldría entero.</summary>
    internal static string? UltimasCifras(string? documento)
    {
        var cifras = string.Concat((documento ?? string.Empty).Where(char.IsAsciiDigit));
        return cifras.Length > 3 ? cifras[^3..] : null;
    }

    private static List<ResumenPermanenciaDto> Resumir(IEnumerable<Grupo> grupos, int laborables) =>
        Ordenar(grupos.Select(grupo => grupo.Resumen(laborables)));

    // Dos filas que empatan en todo solo se distinguen por la procedencia, si la llevan (el Trabajador no lleva Id): desempata ella.
    private static List<ResumenPermanenciaDto> Ordenar(IEnumerable<ResumenPermanenciaDto> resumenes) =>
        resumenes
            .OrderBy(r => r.Nombre ?? string.Empty, StringComparer.InvariantCultureIgnoreCase).ThenBy(r => r.Id)
            .ThenByDescending(r => r.Dias).ThenByDescending(r => r.Permanencia)
            .ThenByDescending(r => r.Ingresos).ThenByDescending(r => r.IngresosSinSalida)
            .ThenByDescending(r => r.CentrosVisitados).ThenByDescending(r => r.Trabajadores)
            .ThenBy(r => Desempate(r.Procedencia), StringComparer.Ordinal)
            .ToList();

    private static string Desempate(ProcedenciaPermanenciaDto? procedencia) =>
        procedencia is null ? string.Empty : string.Join('\n', [.. procedencia.EmpresasContratistas, .. procedencia.Centros, procedencia.UltimasCifrasDocumento]);
}
