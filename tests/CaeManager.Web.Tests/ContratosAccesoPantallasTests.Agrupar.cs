using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>Pastilla «Agrupar» del listado de contratos de acceso, como en los listados de gestión documental.</summary>
public partial class ContratosAccesoPantallasTests
{
    [Theory]
    [InlineData("centro", "Almacén Sur", "Planta Zaragoza Norte")]
    [InlineData("empresa", "Andamios Aragón S.L.", "Montajes Moncayo S.L.")]
    public async Task Agrupar_reune_los_contratos_bajo_cabeceras_plegadas_que_dicen_sus_incidencias(string clave, string primero, string segundo)
    {
        var activo = ContratoNuevo(EstadoContratoAcceso.Activo);
        var suspendido = ContratoNuevo(EstadoContratoAcceso.Suspendido);
        var rechazado = ContratoNuevo(EstadoContratoAcceso.Rechazado) with { CentroId = Guid.NewGuid(), EmpresaContratistaId = Guid.NewGuid() };
        var mediador = Preparar(activo, suspendido, rechazado);
        mediador.NombresPorContrato[rechazado.Id] = Datos(rechazado.Id, "Andamios Aragón S.L.", "Almacén Sur", "Logística Delta Sur S.A.");
        var cut = Cargada(Render<ContratosAccesoLista>());

        await AgruparAsync(cut, clave);

        var cabeceras = cut.FindComponents<CabeceraGrupoLista>().Select(c => c.Instance).ToList();
        cabeceras.Select(c => c.Nombre).Should().Equal(primero, segundo);
        cabeceras.Select(c => c.Total).Should().Equal(1, 2);
        cabeceras[0].Resumen.Should().Equal(new ResumenEstadoGrupo(TonoBadge.Peligro, "1 rechazado"));
        cabeceras[1].Resumen.Should().Equal(new ResumenEstadoGrupo(TonoBadge.Advertencia, "1 suspendido"));
        cut.FindAll("tbody tr[data-contrato]").Should().BeEmpty("los grupos nacen plegados");
        cut.FindComponent<PaginadorSimple>().Instance.TotalElementos.Should().Be(3, "agrupada, el pie sigue diciendo el total");

        await cut.Find("tr.fila-grupo-tabla button").ClickAsync(new());
        cut.FindAll("tbody tr[data-contrato]").Should().ContainSingle();

        await AgruparAsync(cut, null);
        cut.FindAll("tr.fila-grupo-tabla").Should().BeEmpty();
        cut.FindAll("tbody tr[data-contrato]").Should().HaveCount(3);
    }

    [Fact]
    public async Task Dos_Centros_con_el_mismo_nombre_se_distinguen_por_su_Cliente()
    {
        var uno = ContratoNuevo(EstadoContratoAcceso.Activo);
        var otro = ContratoNuevo(EstadoContratoAcceso.Activo) with { CentroId = Guid.NewGuid() };
        var mediador = Preparar(uno, otro);
        mediador.NombresPorContrato[uno.Id] = Datos(uno.Id, "Montajes Moncayo S.L.", "Nave Central", "Cliente Beta");
        mediador.NombresPorContrato[otro.Id] = Datos(otro.Id, "Montajes Moncayo S.L.", "Nave Central", "Cliente Alfa");
        var cut = Cargada(Render<ContratosAccesoLista>());

        await AgruparAsync(cut, "centro");

        cut.FindComponents<CabeceraGrupoLista>().Select(c => c.Instance.Nombre)
            .Should().Equal("Nave Central · Cliente Alfa", "Nave Central · Cliente Beta");
    }

    [Fact]
    public async Task Mientras_carga_la_agrupacion_no_hay_cabeceras_con_totales_de_la_pagina_anterior()
    {
        var contratos = Enumerable.Range(0, 21).Select(_ => ContratoNuevo(EstadoContratoAcceso.Activo)).ToArray();
        var mediador = Preparar(contratos);
        var cut = Cargada(Render<ContratosAccesoLista>());
        var puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.EsperaPagina = puerta;

        var cambio = AgruparAsync(cut, "centro");

        cut.FindComponents<CabeceraGrupoLista>().Should().BeEmpty();
        puerta.SetResult();
        await cambio;
        cut.FindComponent<CabeceraGrupoLista>().Instance.Total.Should().Be(21);
    }

    private static DatosFilaContratoAccesoDto Datos(Guid id, string empresa, string centro, string cliente) =>
        new(id, empresa, "B12345674", centro, cliente);

    private static Task AgruparAsync(IRenderedComponent<ContratosAccesoLista> cut, string? clave) =>
        cut.InvokeAsync(() => cut.FindComponent<DesplegableAgrupar>().Instance.ValorChanged.InvokeAsync(clave));
}
