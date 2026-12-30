using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Proyectos;

namespace CaeManager.Application.Dashboard;

/// <summary>
/// Corte de mes de la Facturación y de <see cref="PeriodoKpi"/>. Decisión D-4 (C-12): desde noviembre de 2026
/// el mes empieza a medianoche del día de negocio (<see cref="DiaDeNegocio"/>, Europe/Madrid), como en el Cuadro de
/// dirección (<c>MesCuadroDireccion</c>); los meses anteriores conservan el corte UTC con el que ya se vieron, de modo
/// que no se altera ninguna cifra de un mes cerrado salvo en la frontera: el enlace es continuo, el fin de octubre de 2026 es el inicio de
/// noviembre, así que ninguna hora se cuenta dos veces ni se pierde; el precio es que lo creado el 31 de octubre entre las
/// 23:00 y las 24:00 UTC pasa de octubre a noviembre (la única hora de un mes anterior que cambia de mes).
/// </summary>
public static class CorteDeMesDeNegocio
{
    /// <summary>Primer mes que se corta por el día de negocio.</summary>
    public static readonly DateOnly PrimerMesEnMadrid = new(2026, 11, 1);

    /// <summary>
    /// Primer mes en el que darse de baja el día 1 ya no cuenta (decisión de Chris, 2026-12-26). La baja es el primer día que ya
    /// no se está, así que quien se da de baja el día 1 no estuvo ningún día de ese mes. Los meses anteriores conservan la regla
    /// con la que ya se vieron: estas cifras se calculan al consultarlas, y cambiarla sin fecha tocaría meses cerrados.
    /// </summary>
    public static readonly DateOnly PrimerMesSinLaBajaDelDiaUno = new(2027, 1, 1);

    /// <summary>Primer mes nuevo tras la decisión de 29/12/2026 sobre altas y bajas sin actividad.</summary>
    public static readonly DateTime InicioAltasConActividadUtc = InicioEnUtc(2027, 1);

    private static readonly DateTime InstanteDeCambio = DiaDeNegocio.InicioEnUtc(PrimerMesEnMadrid);

    /// <summary>Inicio (UTC) de la medianoche de <paramref name="dia"/>: de Madrid desde el primer mes de negocio, UTC antes.</summary>
    public static DateTime InicioDeDiaEnUtc(DateOnly dia) =>
        dia >= PrimerMesEnMadrid
            ? DiaDeNegocio.InicioEnUtc(dia)
            : dia.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    /// <summary>Instante (UTC) en que empieza el mes.</summary>
    public static DateTime InicioEnUtc(int anyo, int mes) => InicioDeDiaEnUtc(new DateOnly(anyo, mes, 1));

    /// <summary>Instante (UTC), exclusivo, en que termina el mes.</summary>
    public static DateTime FinEnUtc(int anyo, int mes) => InicioDeDiaEnUtc(new DateOnly(anyo, mes, 1).AddMonths(1));

    /// <summary>
    /// La fecha de baja más temprana con la que un Trabajador o un técnico de obra todavía cuenta en el mes que empieza en
    /// <paramref name="inicioDelMes"/>. La usan <see cref="AsignacionesEnMes"/> y <see cref="TecnicosEnMes"/>.
    /// La excepción es la baja que acompaña al cierre de una obra: su fecha es el último día abierto, no el primero sin estar.
    /// </summary>
    public static DateOnly PrimeraBajaQueCuentaEn(DateOnly inicioDelMes) =>
        inicioDelMes >= PrimerMesSinLaBajaDelDiaUno ? inicioDelMes.AddDays(1) : inicioDelMes;

    /// <summary>El día al que pertenece un instante UTC según este corte: UTC antes del cambio, de negocio después.</summary>
    public static DateOnly DiaDe(DateTime instanteUtc)
    {
        var utc = DateTime.SpecifyKind(instanteUtc, DateTimeKind.Utc);
        return utc < InstanteDeCambio ? DateOnly.FromDateTime(utc) : DiaDeNegocio.De(utc);
    }

    /// <summary>El mes al que pertenece un instante UTC según este corte.</summary>
    public static (int Anyo, int Mes) MesDe(DateTime instanteUtc)
    {
        var dia = DiaDe(instanteUtc);
        return (dia.Year, dia.Month);
    }

    /// <summary>
    /// Asignaciones a Centros que cuentan en el mes que empieza en <paramref name="inicio"/> y acaba en <paramref name="fin"/>.
    /// Es la regla única del resumen de facturación y de la facturación estimada de los KPI, como <see cref="TecnicosEnMes"/>:
    /// desde <see cref="PrimerMesSinLaBajaDelDiaUno"/> quien se da de baja el día 1 no cuenta ese mes. Los meses anteriores conservan la regla con la que ya se vieron.
    /// </summary>
    public static IQueryable<Asignacion> AsignacionesEnMes(IQueryable<Asignacion> asignaciones, DateOnly inicio, DateOnly fin) =>
        asignaciones.Where(Asignacion.FacturableEnMes(fin, PrimeraBajaQueCuentaEn(inicio)));

    /// <summary>
    /// Técnicos de <paramref name="proyectos"/> que cuentan en el mes. Quien está en dos obras sale dos veces.
    /// Quien iba a empezar después del cierre de la obra no llegó a estar en ella, aunque su baja sea la del cierre.
    /// </summary>
    public static IQueryable<ProyectoTecnico> TecnicosEnMes(
        IQueryable<Proyecto> proyectos, IQueryable<ProyectoTecnico> tecnicos, DateOnly inicio, DateOnly fin)
    {
        var conLaReglaAnterior = inicio < PrimerMesSinLaBajaDelDiaUno;
        return from tecnico in tecnicos.Where(ProyectoTecnico.FacturableEnMes(inicio, fin, PrimeraBajaQueCuentaEn(inicio)))
               join proyecto in proyectos.Where(Proyecto.ObraFacturableEnMesQueEmpiezaEl(inicio))
                   on tecnico.ProyectoId equals proyecto.Id
               where conLaReglaAnterior || proyecto.FechaCierreReal == null || tecnico.FechaAlta <= proyecto.FechaCierreReal
               select tecnico;
    }
}
