using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Features.Dashboard.Pages;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static CaeManager.Web.Tests.RequerimientosTenantTecConBackendTests;

namespace CaeManager.Web.Tests;

public partial class InicioGen2Tests
{
    private const string EnlacesRequerimientos = ".avisos-requerimientos a";

    private static RequerimientoTecDto PendienteDeSubir() =>
        Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", false);

    private IRenderedComponent<Inicio> ConRequerimientos(IReadOnlyList<RequerimientoTecDto> filas,
        string rol = Roles.Administrador, string cultura = "es-ES")
    {
        var registro = InboundServicios.Registrar(new ServiceCollection())
            .Select(d => d.ImplementationInstance).OfType<ComponenteDeInicio>()
            .Single(c => c.Componente == typeof(AvisoRequerimientosAlInicio));
        Services.AddSingleton(registro);
        Services.AddLogging();
        var lector = new MediadorPorFuncion(_ => filas);
        Services.AddSingleton<ISender>(lector);

        var cut = Renderizar(new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } }, rol: rol, cultura: cultura);
        cut.FindComponents<AvisoRequerimientosAlInicio>().Should().ContainSingle();
        if (rol == Roles.Administrador)
            lector.Enviadas.Should().ContainSingle().Which.Should().Be(new ObtenerRequerimientosTecQuery(ConVeredictos: true, AvisarSinPermiso: false));
        else
            lector.Enviadas.Should().BeEmpty();
        return cut;
    }

    [Theory]
    [InlineData("es-ES", "Pendiente de subir")]
    [InlineData("ca-ES", "Pendent de pujar")]
    public void Inicio_enlaza_el_documento_pedido_que_falta(string cultura, string estado)
    {
        var fila = PendienteDeSubir();
        var cut = ConRequerimientos([fila], cultura: cultura);
        var enlace = cut.FindAll(EnlacesRequerimientos).Single();
        enlace.GetAttribute("href").Should().Be($"/inbound/requerimientos?detalle={fila.Id}");
        enlace.TextContent.Should().Contain(estado).And.Contain("Seguro").And.Contain("Montajes")
            .And.Contain(fila.ClienteEmpresarialNombre).And.Contain(fila.CentroNombre);
    }

    [Theory]
    [InlineData(false, false, "Rechazado")]
    [InlineData(true, false, "Incompleto")]
    [InlineData(true, true, "Incompleto")]
    public void Inicio_muestra_el_motivo_del_documento_que_hay_que_corregir(bool incompleto, bool sustituta, string estado)
    {
        var rechazo = new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, "Falta la firma.", DateTime.UtcNow, Guid.NewGuid(), incompleto);
        var fila = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Ana", true, veredicto: sustituta
            ? new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Aceptada, null, DateTime.UtcNow, Guid.NewGuid()) : rechazo)
            with { RechazoSustituta = sustituta ? rechazo : null };

        var enlace = ConRequerimientos([fila]).FindAll(EnlacesRequerimientos).Single();
        enlace.TextContent.Should().Contain("Formación").And.Contain("Ana").And.Contain(estado).And.Contain("Falta la firma.");
        enlace.GetAttribute("href").Should().Be($"/inbound/requerimientos?detalle={fila.Id}");
    }

    [Theory]
    [InlineData(EstadoDocumento.Proximo)]
    [InlineData(EstadoDocumento.Urgente)]
    public void Inicio_usa_la_vigencia_calculada_por_Requerimientos(EstadoDocumento estado)
    {
        var fila = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", true,
            estadoDocumento: estado, vence: new DateOnly(2027, 1, 8));
        var enlace = ConRequerimientos([fila]).FindAll(EnlacesRequerimientos).Single();
        enlace.TextContent.Should().Contain("Vence el 08/01/2027");
        enlace.GetAttribute("href").Should().Be($"/inbound/requerimientos?detalle={fila.Id}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sin_tareas_no_hay_tarjeta(bool vacio)
    {
        var cut = ConRequerimientos(vacio ? [] : [Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", true)]);
        cut.FindComponent<AvisoRequerimientosAlInicio>().Markup.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.Consulta)]
    [InlineData(Roles.Cliente)]
    public void Sin_el_rol_de_Requerimientos_no_lee_ni_muestra_el_aviso(string rol)
    {
        var cut = ConRequerimientos([PendienteDeSubir()], rol);
        cut.FindComponent<AvisoRequerimientosAlInicio>().Markup.Should().BeEmpty();
    }

    private sealed class SeleccionDeRequerimientos : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; private set; } = Guid.NewGuid();
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public void Retirar()
        {
            var anterior = TenantId!.Value;
            TenantId = null;
            TenantSeleccionadoRetirado?.Invoke(anterior);
        }
    }

    [Fact]
    public async Task Al_retirar_la_seleccion_del_Tenant_se_retiran_los_documentos()
    {
        var seleccion = new SeleccionDeRequerimientos();
        Services.AddSingleton<ITenantActual>(seleccion);
        Services.AddSingleton<ISender>(new MediadorPorFuncion(_ => new[] { PendienteDeSubir() }));
        Services.AddLocalization();
        Services.AddLogging();
        AddAuthorization().SetAuthorized("ana").SetRoles(Roles.Administrador);
        var cut = Render<AvisoRequerimientosAlInicio>();
        cut.FindAll(EnlacesRequerimientos).Should().ContainSingle();

        await cut.InvokeAsync(seleccion.Retirar);

        cut.Markup.Should().BeEmpty();
    }
}
