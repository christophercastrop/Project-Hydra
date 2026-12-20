using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public partial class ObtenerPresentesAhoraQueryTests
{
    private AptoHoyDto FilaImpresion() => new(_ana, "Ana Pérez", "****678Z", _contratoA.Id, _montajes.Id, null,
        EstadoAptitudInbound.Apto, null, null, null, null, ProyeccionCompleta: false);

    private PrepararImpresionAptosHoyQueryHandler Impresion(MediatorFalso mediador,
        RegistroExportacionFalso traza, AlcanceDatosServiceFalso? cartera = null) =>
        new(new Puerta(CapacidadInbound.ValidarInbound, CapacidadInbound.LeerInbound),
            cartera ?? new AlcanceDatosServiceFalso(), _centros, _empresas, mediador, _contratos,
            new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_portero)), _tenant, traza, new RelojLista());

    [Fact]
    public async Task Impresion_solo_usa_la_proyeccion_restringida_y_no_guarda_el_contenido()
    {
        var mediador = new MediatorFalso { Respuesta = new[] { FilaImpresion() } };
        var copia = await Impresion(mediador, _salidas).Handle(new(_centroA.Id), default);

        copia!.Centro.Should().Be(_centroA.Nombre);
        copia.Personas.Should().Equal(new FilaImpresionAptosHoyDto("Ana Pérez", "****678Z", _montajes.RazonSocial, true));
        mediador.Enviados.Should().HaveCount(2).And.OnlyContain(q => q.Equals(
            new ObtenerAptosHoyDelCentroQuery(_centroA.Id) { DiaImpresion = Lunes }));
        var criterios = _salidas.Filas.Single().Criterios;
        criterios.Keys.Should().BeEquivalentTo(["centroId", "consultaUtc", "finalidad"]);
        criterios["finalidad"].Should().Be("impresion-aptos-hoy");
        criterios["centroId"].Should().Be(_centroA.Id.ToString("D"));
    }

    [Fact]
    public async Task Impresion_no_entrega_la_copia_si_cambia_la_aptitud_durante_la_traza()
    {
        var fila = FilaImpresion();
        var mediador = new MediatorFalso { Respuesta = new[] { fila } };
        var traza = new RegistroExportacionFalso
        {
            AlRegistrar = () => mediador.Respuesta = new[] { fila with { Estado = EstadoAptitudInbound.NoApto } }
        };
        (await Impresion(mediador, traza).Handle(new(_centroA.Id), default)).Should().BeNull();
        traza.Filas.Should().ContainSingle();
    }

    [Fact]
    public async Task Impresion_no_lee_fuera_de_cartera_y_descarta_la_proyeccion_completa()
    {
        var mediador = new MediatorFalso { Respuesta = new[] { FilaImpresion() with { ProyeccionCompleta = true } } };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []);
        (await Impresion(mediador, _salidas, cartera).Handle(new(_centroA.Id), default)).Should().BeNull();
        mediador.Enviados.Should().BeEmpty();
        (await Impresion(mediador, _salidas).Handle(new(_centroA.Id), default)).Should().BeNull();
        mediador.Enviados.Should().ContainSingle();
        _salidas.Filas.Should().BeEmpty();
    }
}
