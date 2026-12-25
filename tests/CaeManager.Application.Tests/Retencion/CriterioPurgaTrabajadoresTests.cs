using CaeManager.Application.Retencion;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Retencion;

/// <summary>
/// El criterio de purga de Trabajadores: el plazo cuenta desde el cese (baja en la Empresa o papelera, sin Asignaciones
/// activas), por la fecha más tardía de las que constan. Se ejecuta aquí sobre LINQ a objetos; la traducción a SQL la
/// prueba la suite de integración en CI.
/// </summary>
public class CriterioPurgaTrabajadoresTests
{
    private static readonly DateOnly Corte = new(2021, 6, 10);

    /// <summary>En horario de verano (UTC+2), el día de corte termina en Madrid a las 22:00 UTC.</summary>
    private static readonly DateTime UltimoInstanteDelCorte = new(2021, 6, 10, 21, 59, 59, DateTimeKind.Utc);

    [Fact]
    public void La_baja_en_la_Empresa_cuenta_hasta_el_mismo_dia_de_corte()
    {
        EsPurgable(TrabajadorConBaja(Corte)).Should().BeTrue("nunca tuvo Asignación y la baja basta");
        EsPurgable(TrabajadorConBaja(Corte.AddDays(1))).Should().BeFalse();
    }

    [Fact]
    public void La_papelera_cuenta_por_su_dia_de_negocio_en_Madrid_hasta_el_final_del_dia_de_corte()
    {
        EsPurgable(EnPapelera(null, UltimoInstanteDelCorte)).Should().BeTrue("sin baja en la Empresa, la papelera es el cese");
        EsPurgable(EnPapelera(null, UltimoInstanteDelCorte.AddSeconds(1))).Should().BeFalse("en Madrid ya es el día siguiente");
    }

    [Fact]
    public void En_horario_de_invierno_el_dia_de_corte_en_Madrid_termina_a_las_23_UTC()
    {
        var corte = new DateOnly(2021, 1, 10);

        EsPurgable(EnPapelera(null, new DateTime(2021, 1, 10, 22, 59, 59, DateTimeKind.Utc)), corte).Should().BeTrue();
        EsPurgable(EnPapelera(null, new DateTime(2021, 1, 10, 23, 0, 0, DateTimeKind.Utc)), corte).Should().BeFalse();
    }

    [Fact]
    public void Con_baja_y_papelera_cuenta_la_mas_tardia()
    {
        EsPurgable(EnPapelera(Corte, UltimoInstanteDelCorte)).Should().BeTrue();
        EsPurgable(EnPapelera(Corte.AddYears(-3), UltimoInstanteDelCorte.AddSeconds(1))).Should().BeFalse("manda la papelera");
        EsPurgable(EnPapelera(Corte.AddDays(1), UltimoInstanteDelCorte.AddYears(-3))).Should().BeFalse("manda la baja en la Empresa");
    }

    [Fact]
    public void La_ultima_Asignacion_retrasa_el_inicio_del_plazo()
    {
        var trabajador = TrabajadorConBaja(Corte.AddYears(-2));

        EsPurgable(trabajador, Corte, Baja(trabajador, Corte.AddYears(-3)), Baja(trabajador, Corte)).Should().BeTrue();
        EsPurgable(trabajador, Corte, Baja(trabajador, Corte.AddYears(-3)), Baja(trabajador, Corte.AddDays(1))).Should().BeFalse();
    }

    [Fact]
    public void Una_Asignacion_activa_mantiene_la_relacion()
    {
        var deBaja = TrabajadorConBaja(Corte.AddYears(-2));
        var enPapelera = EnPapelera(null, UltimoInstanteDelCorte.AddYears(-2));

        EsPurgable(deBaja, Corte, Baja(deBaja, Corte.AddYears(-2)), Activa(deBaja)).Should().BeFalse();
        EsPurgable(enPapelera, Corte, Activa(enPapelera)).Should().BeFalse();
        EsPurgable(deBaja, Corte, Activa(enPapelera)).Should().BeTrue("la Asignación activa es de otro Trabajador");
    }

    [Fact]
    public void Terminar_todas_las_Asignaciones_no_es_un_cese()
    {
        var contratado = TrabajadorConBaja(null);

        EsPurgable(contratado, Corte, Baja(contratado, Corte.AddYears(-10))).Should().BeFalse();
    }

    [Fact]
    public void Sin_Asignaciones_ni_baja_ni_papelera_no_hay_cese() =>
        EsPurgable(TrabajadorConBaja(null)).Should().BeFalse();

    [Fact]
    public void Un_Trabajador_ya_anonimizado_no_vuelve_a_entrar()
    {
        // La anonimización borra la fecha de baja; la papelera mantiene aquí el cese, para que solo decida la anonimización.
        var trabajador = EnPapelera(Corte.AddYears(-2), UltimoInstanteDelCorte.AddYears(-2));
        EsPurgable(trabajador).Should().BeTrue("control: antes de anonimizar sí entra");

        trabajador.Anonimizar(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        EsPurgable(trabajador).Should().BeFalse();
    }

    [Fact]
    public void La_ultima_Visita_retrasa_el_inicio_del_plazo()
    {
        var trabajador = TrabajadorConBaja(Corte.AddYears(-2));

        EsPurgableCon(trabajador, VisitasDePrueba.Hasta(Corte).Con(trabajador)).Should().BeTrue("termina el mismo día de corte");
        EsPurgableCon(trabajador, VisitasDePrueba.Hasta(Corte.AddDays(1)).Con(trabajador)).Should().BeFalse();
        EsPurgableCon(trabajador, VisitasDePrueba.Hasta(Corte.AddYears(20)).Con(trabajador)).Should().BeFalse("una Visita futura también cuenta");
        EsPurgableCon(EnPapelera(null, UltimoInstanteDelCorte), VisitasDePrueba.Hasta(Corte.AddDays(1)).Con(trabajador))
            .Should().BeTrue("la Visita es de otro Trabajador");
        var enPapelera = EnPapelera(null, UltimoInstanteDelCorte);
        EsPurgableCon(enPapelera, VisitasDePrueba.Hasta(Corte.AddDays(1)).Con(trabajador, enPapelera)).Should().BeFalse("también si el cese es la papelera");
    }

    [Fact]
    public void Una_Visita_cancelada_en_la_papelera_o_sin_el_Trabajador_no_cuenta()
    {
        var trabajador = TrabajadorConBaja(Corte.AddYears(-2));
        var posterior = Corte.AddYears(1);

        EsPurgableCon(trabajador, VisitasDePrueba.Hasta(posterior).Con(trabajador)).Should().BeFalse("control: esta sí cuenta");
        EsPurgableCon(trabajador, VisitasDePrueba.Cancelada(posterior).Con(trabajador)).Should().BeTrue();
        EsPurgableCon(trabajador, VisitasDePrueba.EnPapelera(posterior).Con(trabajador)).Should().BeTrue();
        EsPurgableCon(trabajador, VisitasDePrueba.Hasta(posterior).Con()).Should().BeTrue("se le quitó de la Visita");
    }

    [Fact]
    public void Una_Visita_sin_baja_ni_papelera_no_es_un_cese()
    {
        var contratado = TrabajadorConBaja(null);

        EsPurgableCon(contratado, VisitasDePrueba.Hasta(Corte.AddYears(-10)).Con(contratado)).Should().BeFalse();
    }

    /// <summary>
    /// Las dos expresiones del cese dicen lo mismo: un Trabajador es purgable cuando lo es, con el mismo plazo, un
    /// Documento suyo todavía vigente y emitido antes, que solo puede entrar por el cese.
    /// </summary>
    [Fact]
    public void Coincide_con_el_cese_del_criterio_de_Documentos_en_toda_la_rejilla()
    {
        const int anios = 5;
        var hoy = Corte.AddYears(anios);
        var tipo = new TipoDocumento("Tipo", vigenciaMeses: 12, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Trabajador);
        tipo.FijarPlazoRetencionDocumentos(anios);
        var fechas = new DateOnly?[] { null, Corte.AddYears(-1), Corte, Corte.AddDays(1), Corte.AddYears(1) };
        var papeleras = new DateTime?[] { null, UltimoInstanteDelCorte, UltimoInstanteDelCorte.AddSeconds(1), UltimoInstanteDelCorte.AddYears(1) };
        var visitas = new Visita?[]
        {
            null, VisitasDePrueba.Hasta(Corte), VisitasDePrueba.Hasta(Corte.AddDays(1)), VisitasDePrueba.Hasta(hoy.AddYears(1)),
            VisitasDePrueba.Cancelada(Corte.AddDays(1)),
        };
        var purgables = 0;
        var retrasadosPorLaVisita = 0;

        foreach (var baja in fechas)
            foreach (var papelera in papeleras)
                foreach (var finAsignacion in fechas)
                    foreach (var (conActiva, visita) in visitas.SelectMany(v => new[] { (false, v), (true, v) }))
                    {
                        var trabajador = papelera is { } p ? EnPapelera(baja, p) : TrabajadorConBaja(baja);
                        var asignaciones = new List<Asignacion>();
                        if (finAsignacion is { } fin) asignaciones.Add(Baja(trabajador, fin));
                        if (conActiva) asignaciones.Add(Activa(trabajador));
                        var finesDeVisita = visita?.Con(trabajador) ?? VisitasDePrueba.Ninguna;
                        var documento = Documento.DeTrabajador(
                            trabajador.Id, tipo.Id, new DateOnly(2015, 1, 1), VigenciaDocumento.VenceEl(hoy.AddYears(1)));

                        var porDocumentos = CriterioPurgaDocumentos.Candidatos(
                            new[] { documento }.AsQueryable(), new[] { tipo }.AsQueryable(), new[] { trabajador }.AsQueryable(),
                            asignaciones.AsQueryable(), finesDeVisita, anios, hoy).Any();
                        var porTrabajadores = EsPurgableCon(trabajador, finesDeVisita, [.. asignaciones]);

                        porTrabajadores.Should().Be(porDocumentos,
                            $"baja {baja}, papelera {papelera}, fin de Asignación {finAsignacion}, con activa {conActiva}, " +
                            $"Visita hasta {visita?.FechaFin}, cancelada {visita?.EstaCancelada}");
                        if (porTrabajadores) purgables++;
                        else if (EsPurgable(trabajador, Corte, [.. asignaciones])) retrasadosPorLaVisita++;
                    }

        purgables.Should().BePositive("control: la rejilla tiene ceses cumplidos");
        retrasadosPorLaVisita.Should().BePositive("control: la rejilla tiene ceses que solo retrasa la Visita");
    }

    private static bool EsPurgable(Trabajador trabajador) => EsPurgable(trabajador, Corte);

    private static bool EsPurgable(Trabajador trabajador, DateOnly corte, params Asignacion[] asignaciones) =>
        CriterioPurgaTrabajadores.Purgables(
            new[] { trabajador }.AsQueryable(), asignaciones.AsQueryable(), VisitasDePrueba.Ninguna, corte).Any();

    private static bool EsPurgableCon(
        Trabajador trabajador, IQueryable<FinDeVisitaDeTrabajador> finesDeVisita, params Asignacion[] asignaciones) =>
        CriterioPurgaTrabajadores.Purgables(
            new[] { trabajador }.AsQueryable(), asignaciones.AsQueryable(), finesDeVisita, Corte).Any();

    private static Trabajador TrabajadorConBaja(DateOnly? baja)
    {
        var trabajador = Trabajador.DeEmpresa(
            Guid.NewGuid(), "Manuel", "Moreno", "AB1234567", new DateOnly(1985, 1, 1), null, null, null);
        trabajador.ActualizarFicha(null, null, new DateOnly(1985, 1, 1), null, null, null, baja, null, null, null, null);
        return trabajador;
    }

    /// <summary>El dominio fecha el envío a la papelera con la hora real; para los límites exactos se fija el instante.</summary>
    private static Trabajador EnPapelera(DateOnly? baja, DateTime enUtc)
    {
        var trabajador = TrabajadorConBaja(baja);
        trabajador.MarcarComoEliminado(Guid.NewGuid());
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.EliminadoEnUtc))!.SetValue(trabajador, enUtc);
        return trabajador;
    }

    private static Asignacion Baja(Trabajador trabajador, DateOnly fecha)
    {
        var asignacion = new Asignacion(trabajador.Id, Guid.NewGuid(), fecha.AddYears(-1));
        asignacion.DarDeBaja(fecha);
        return asignacion;
    }

    private static Asignacion Activa(Trabajador trabajador) => new(trabajador.Id, Guid.NewGuid(), Corte.AddYears(-1));
}
