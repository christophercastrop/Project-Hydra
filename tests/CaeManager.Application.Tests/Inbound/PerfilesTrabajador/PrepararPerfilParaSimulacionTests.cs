using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.PerfilesTrabajador;

public class PrepararPerfilParaSimulacionTests
{
    private readonly Guid _tce = Guid.NewGuid(), _tec = Guid.NewGuid(), _contrato = Guid.NewGuid(), _persona = Guid.NewGuid();
    private readonly DateOnly _dia = new(2026, 12, 17);
    private readonly CatalogoBaseQueryContextFalso _catalogo = new();

    [Fact]
    public async Task Los_dos_lados_resuelven_un_documento_para_tres_niveles_y_no_anticipan_la_declaracion_de_manana()
    {
        var puesto = PuestoCatalogo.Nuevo("electricista", "Electricista");
        var actividad = new ActividadCatalogo("montaje", "Montaje");
        var riesgo = RiesgoCatalogo.Nuevo("altura", "Altura");
        _catalogo.Puestos.Add(puesto);
        _catalogo.Actividades.Add(actividad);
        _catalogo.Riesgos.Add(riesgo);
        var preparar = new PrepararPerfilParaSimulacion(_catalogo);
        var declaracion = new DeclaracionPerfilTrabajador(_dia, puesto.Codigo, [actividad.Codigo], [riesgo.Codigo], Guid.NewGuid());
        var lectura = new PerfilInboundDto(_persona, puesto.Codigo, [actividad.Codigo, actividad.Codigo], [riesgo.Codigo]);
        var tec = await preparar.DesdeTecAsync(_tce, _contrato, _tec, _persona, declaracion, _dia, default);
        var tce = await preparar.DesdeTceAsync(_tce, _contrato, _tec, _persona, lectura, default);
        tce.Perfil.Should().NotBeNull().And.BeEquivalentTo(tec.Perfil);
        tce.Incidencias.Should().BeEmpty();

        var tipo = new TipoDocumento("Formación", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        PlantillaRequisitos[] plantillas = [PlantillaRequisitos.ParaPuesto(puesto),
            PlantillaRequisitos.ParaActividad(actividad), PlantillaRequisitos.ParaRiesgo(riesgo)];
        foreach (var plantilla in plantillas)
        {
            var requisito = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
                ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            var sello = typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!;
            sello.SetValue(plantilla, _tce);
            sello.SetValue(requisito, _tce);
        }

        RequisitoEfectivo Simular(PreparacionPerfil perfil) => ResolucionRequisitosPorCapas.SimularParaTrabajador(
            [], _tce, _contrato, 0, _tec, _persona, null, _dia, perfil.Perfil, [], plantillas, [], [], []).Single();
        var resultado = Simular(tec);
        resultado.CubreNiveles.Should().Be(3);
        Simular(tce).Niveles.Select(n => n.Requisito!.Id).Should().Equal(resultado.Niveles.Select(n => n.Requisito!.Id));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            preparar.DesdeTecAsync(_tce, _contrato, _tec, _persona, declaracion, _dia.AddDays(-1), default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            preparar.DesdeTceAsync(_tce, _contrato, _tec, Guid.NewGuid(), lectura, default));
    }

    [Fact]
    public async Task La_previa_no_interpreta_un_catalogo_incompleto_como_ausencia_de_exigencias()
    {
        var actividad = new ActividadCatalogo("montaje", "Montaje");
        actividad.Retirar();
        _catalogo.Actividades.Add(actividad);
        _catalogo.Riesgos.AddRange([RiesgoCatalogo.Nuevo("altura", "Uno"), RiesgoCatalogo.Nuevo("altura", "Dos")]);
        var lectura = new PerfilInboundDto(_persona, "electricista", ["montaje"], ["altura"]);
        var resultado = await new PrepararPerfilParaSimulacion(_catalogo)
            .DesdeTceAsync(_tce, _contrato, _tec, _persona, lectura, default);
        resultado.Perfil.Should().BeNull();
        resultado.Incidencias.Select(i => i.Problema).Should().Equal(ProblemaReferenciaPerfil.Ausente,
            ProblemaReferenciaPerfil.Retirada, ProblemaReferenciaPerfil.Ambigua);
    }
}
