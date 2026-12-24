using System.Globalization;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>
/// Pulso semanal del equipo: la semana es la de la hora peninsular, también en las que cambia la hora, y el recuento por
/// día agrupado en la consulta da lo mismo que <see cref="DiaDeNegocio.De(DateTime)"/> instante a instante. La traducción a
/// PostgreSQL, en <c>ConsultasLigerasDeInicioBajoRlsTests</c>.
/// </summary>
public class ObtenerPulsoEquipoQueryHandlerTests
{
    private static readonly DateTimeOffset MiercolesDeInvierno = Utc("2026-12-23T12:00:00Z");

    private readonly MundoAcreditaciones _mundo = new();

    [Theory]
    [InlineData("2026-12-23T12:00:00Z", "2026-12-20T23:00:00Z", "invierno: el lunes empieza a las 23:00 UTC del domingo")]
    [InlineData("2026-07-15T12:00:00Z", "2026-07-12T22:00:00Z", "verano: empieza a las 22:00 UTC del domingo")]
    [InlineData("2026-04-01T12:00:00Z", "2026-03-29T22:00:00Z", "el domingo en que se adelanta la hora ya acaba en horario de verano")]
    [InlineData("2026-10-28T12:00:00Z", "2026-10-25T23:00:00Z", "el domingo en que se atrasa la hora ya acaba en horario de invierno")]
    public async Task La_semana_cambia_a_la_medianoche_peninsular_del_domingo_al_lunes(string ahora, string inicioDelLunes, string porque)
    {
        var documento = DocumentoDeTrabajador();
        var lunes = Utc(inicioDelLunes).UtcDateTime;
        Aprobar(documento, lunes.AddSeconds(-1), lunes, lunes.AddHours(5));

        var pulso = await PulsoAsync(Utc(ahora));

        pulso.ResueltosEstaSemana.Should().Be(2, porque);
        pulso.ResueltosSemanaAnterior.Should().Be(1, porque);
    }

    [Fact]
    public void El_dia_agrupado_en_la_consulta_es_el_dia_de_negocio_de_cada_instante_durante_todo_el_ano()
    {
        var documento = DocumentoDeTrabajador();
        var instantes = Enumerable.Range(0, 366 * 48)
            .Select(i => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(30 * i)).ToArray();
        Aprobar(documento, instantes);

        var porDia = ObtenerPulsoEquipoQueryHandler
            .ContarPorDia(_mundo.DocumentosContexto.AprobacionesDocumento, _mundo.DocumentosContexto.Documentos, null)
            .ToDictionary(d => DateOnly.FromDateTime(d.Dia), d => d.Total);

        porDia.Should().Equal(instantes.GroupBy(i => DiaDeNegocio.De(i)).ToDictionary(g => g.Key, g => g.Count()));
        porDia[new DateOnly(2026, 3, 29)].Should().Be(46, "control: el día del cambio a verano tiene 23 horas");
        porDia[new DateOnly(2026, 10, 25)].Should().Be(50, "control: el día del cambio a invierno tiene 25 horas");
    }

    [Fact]
    public async Task La_mejor_semana_es_la_mas_reciente_de_las_cerradas_empatadas_y_no_la_semana_en_curso()
    {
        var documento = DocumentoDeTrabajador();
        Aprobar(documento, Dia(2026, 11, 3), Dia(2026, 11, 5)); // semana del lunes 2 de noviembre
        Aprobar(documento, Dia(2026, 11, 30), Dia(2026, 12, 6)); // semana del lunes 30 de noviembre
        Aprobar(documento, Dia(2026, 12, 15));
        Aprobar(documento, Dia(2026, 12, 21), Dia(2026, 12, 22), Dia(2026, 12, 23));

        var pulso = await PulsoAsync(MiercolesDeInvierno);

        pulso.Should().Be(new PulsoEquipoDto(3, 1, 2, new DateOnly(2026, 11, 30), EsMejorSemana: true));
    }

    [Fact]
    public async Task Igualar_la_mejor_semana_cerrada_no_es_superarla()
    {
        var documento = DocumentoDeTrabajador();
        Aprobar(documento, Dia(2026, 12, 15), Dia(2026, 12, 22));

        var pulso = await PulsoAsync(MiercolesDeInvierno);

        pulso.Should().Be(new PulsoEquipoDto(1, 1, 1, new DateOnly(2026, 12, 14), EsMejorSemana: false));
    }

    [Fact]
    public async Task Con_solo_la_semana_en_curso_no_hay_mejor_semana_cerrada()
    {
        Aprobar(DocumentoDeTrabajador(), Dia(2026, 12, 22));

        (await PulsoAsync(MiercolesDeInvierno)).Should().Be(new PulsoEquipoDto(1, 0, 0, null, EsMejorSemana: true));
    }

    [Fact]
    public async Task Sin_aprobaciones_el_pulso_es_cero_y_sin_mejor_semana()
    {
        (await PulsoAsync(MiercolesDeInvierno)).Should().Be(new PulsoEquipoDto(0, 0, 0, null, EsMejorSemana: false));
    }

    [Fact]
    public async Task Con_cartera_solo_cuentan_los_Trabajadores_visibles_y_sin_restriccion_todos_los_de_Trabajador()
    {
        var tipo = _mundo.Tipo(RequisitoDocumental.Si);
        var dentro = _mundo.Trabajador("12345678Z");
        var fuera = _mundo.Trabajador("87654321X");
        Aprobar(_mundo.DocumentoDe(dentro, tipo), Dia(2026, 12, 22));
        Aprobar(_mundo.DocumentoDe(fuera, tipo), Dia(2026, 12, 21), Dia(2026, 12, 22), Dia(2026, 12, 15));
        Aprobar(_mundo.DocumentoDeEmpresa(tipo), Dia(2026, 12, 22));

        var conCartera = await PulsoAsync(MiercolesDeInvierno, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [dentro.Id]));
        var carteraVacia = await PulsoAsync(MiercolesDeInvierno, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: []));
        var sinRestriccion = await PulsoAsync(MiercolesDeInvierno);

        conCartera.Should().Be(new PulsoEquipoDto(1, 0, 0, null, EsMejorSemana: true));
        carteraVacia.Should().Be(new PulsoEquipoDto(0, 0, 0, null, EsMejorSemana: false));
        sinRestriccion.Should().Be(new PulsoEquipoDto(3, 1, 1, new DateOnly(2026, 12, 14), EsMejorSemana: true),
            "la aprobación del Documento de Empresa no cuenta");
    }

    private Documento DocumentoDeTrabajador() => _mundo.DocumentoDe(_mundo.Trabajador(), _mundo.Tipo(RequisitoDocumental.Si));

    private void Aprobar(Documento documento, params DateTime[] instantes)
    {
        var creada = typeof(AprobacionDocumento).GetProperty(nameof(AprobacionDocumento.CreadaEnUtc))!;
        foreach (var instante in instantes)
        {
            var aprobacion = AprobacionDocumento.CrearAutomatica(documento.Id, 95);
            creada.SetValue(aprobacion, instante);
            _mundo.DocumentosContexto.ListaAprobacionesDocumento.Add(aprobacion);
        }
    }

    private async Task<PulsoEquipoDto> PulsoAsync(DateTimeOffset ahora, AlcanceDatosServiceFalso? alcance = null)
    {
        using var _ = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(ahora));
        return await new ObtenerPulsoEquipoQueryHandler(_mundo.DocumentosContexto, alcance ?? new AlcanceDatosServiceFalso())
            .Handle(new ObtenerPulsoEquipoQuery(), CancellationToken.None);
    }

    /// <summary>Mediodía UTC de un día: lejos de cualquier corte.</summary>
    private static DateTime Dia(int anyo, int mes, int dia) => new(anyo, mes, dia, 12, 0, 0, DateTimeKind.Utc);

    private static DateTimeOffset Utc(string instante) => DateTimeOffset.Parse(instante, CultureInfo.InvariantCulture);

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
