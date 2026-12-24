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
using System.Runtime.CompilerServices;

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

        await foreach (var ingreso in LeerPorLotesAsync(SinMedioDeSalida(universo), cancellationToken))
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
                grupo.Agregar(ingreso.EntradaUtc, nombre, ingreso.CentroId, trabajador, dia, duracion);
            }
        }

        // El Id desempata el cursor, pero no decide el nombre. MaxBy tomaba la primera coincidencia
        // del universo original. Solo hay que consultarla si en ese instante se registraron nombres distintos.
        foreach (var (clave, grupo) in trabajadores)
            await grupo.ResolverEmpateAsync(universo, clave.Tenant, clave.Trabajador, cancellationToken);

        return new InformePermanenciaDto(desde, hasta, laborables,
            Resumir(trabajadores.Values, laborables), Resumir(empresasContratistas.Values, laborables),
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
            EmpresaContratistaId = i.EmpresaContratistaId,
            EmpresaContratista = i.EmpresaContratista,
            CentroId = i.CentroId,
            Centro = i.Centro,
        });

    // Con reintentos EF puede almacenar el resultado de cada consulta, incluso al enumerar de forma asíncrona.
    // El cursor sigue el orden de la bitácora y distingue entradas del mismo instante sin usar desplazamientos.
    private static async IAsyncEnumerable<IngresoBitacoraDto> LeerPorLotesAsync(
        IQueryable<IngresoBitacoraDto> universo, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int tamano = 512;
        var restantes = universo;
        while (true)
        {
            var lote = restantes.OrderByDescending(i => i.EntradaUtc).ThenByDescending(i => i.EntradaId).Take(tamano);
            var leidos = 0;
            IngresoBitacoraDto? ultimo = null;
            await foreach (var ingreso in lote.AsAsyncEnumerable().WithCancellation(cancellationToken))
            {
                ultimo = ingreso;
                leidos++;
                yield return ingreso;
            }

            if (leidos < tamano || ultimo is null)
                yield break;

            var fecha = ultimo.EntradaUtc;
            var id = ultimo.EntradaId;
            restantes = universo.Where(i => i.EntradaUtc <= fecha
                && (i.EntradaUtc < fecha || (i.EntradaUtc == fecha && i.EntradaId.CompareTo(id) < 0)));
        }
    }

    private sealed class Grupo(Guid? id)
    {
        private readonly HashSet<DateOnly> dias = [];
        private readonly HashSet<Guid> centrosVisitados = [];
        private readonly HashSet<(Guid Tenant, Guid Trabajador)> trabajadores = [];
        private DateTime? ultimaEntrada;
        private string? nombre;
        private bool empateDeNombres;
        private TimeSpan permanencia;
        private int conSalida;
        private int sinSalida;

        public void Agregar(DateTime entrada, string? nombreActual, Guid centro, (Guid, Guid) trabajador,
            DateOnly? dia, TimeSpan duracion)
        {
            if (ultimaEntrada is null || entrada > ultimaEntrada)
            {
                ultimaEntrada = entrada;
                nombre = nombreActual;
                empateDeNombres = false;
            }
            else if (entrada == ultimaEntrada && nombre != nombreActual)
                empateDeNombres = true;
            centrosVisitados.Add(centro);
            trabajadores.Add(trabajador);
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

    // Orden total: dos filas que empatan en todo son indistinguibles (el Trabajador no lleva Id), así que su orden no se nota.
    private static List<ResumenPermanenciaDto> Resumir(IEnumerable<Grupo> grupos, int laborables) =>
        grupos.Select(grupo => grupo.Resumen(laborables))
            .OrderBy(r => r.Nombre ?? string.Empty, StringComparer.InvariantCultureIgnoreCase).ThenBy(r => r.Id)
            .ThenByDescending(r => r.Dias).ThenByDescending(r => r.Permanencia)
            .ThenByDescending(r => r.Ingresos).ThenByDescending(r => r.IngresosSinSalida)
            .ThenByDescending(r => r.CentrosVisitados).ThenByDescending(r => r.Trabajadores)
            .ToList();
}
