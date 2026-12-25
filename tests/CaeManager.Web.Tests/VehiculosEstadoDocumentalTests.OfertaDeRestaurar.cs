using Bunit;
using CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculoRestaurable;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Vehiculos.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

/// <summary>El alta con la matrícula de un Vehículo eliminado ofrece restaurarlo, sin restaurar nada hasta confirmarlo.</summary>
public partial class VehiculosEstadoDocumentalTests
{
    private const string MatriculaRechazada = "La matrícula ya consta.";

    private static MediadorFalso ConAltaRechazada(VehiculoRestaurableDto? restaurable, Result? restauracion = null, string codigo = "Vehiculo.MatriculaDuplicada") => new()
    {
        AltaSinElegirEmpleador = true,
        Almacen = { Vehiculo("Camión grúa") },
        Alta = Result.Fallo<Guid>(Error.Crear(codigo, MatriculaRechazada)),
        Restaurable = restaurable,
        Restauracion = restauracion ?? Result.Exito()
    };

    private static VehiculoRestaurableDto Eliminado(Guid? empleador = null, string? nombreEmpleador = "Montajes Ebro S.L.") =>
        new(Guid.NewGuid(), empleador ?? EmpresaPropia, "Furgoneta vieja", "Transit", nombreEmpleador);

    private async Task<IRenderedComponent<Vehiculos>> GuardarAltaAsync(MediadorFalso mediador)
    {
        var cut = Renderizar(mediador);
        await PulsarAsync(cut, "+ Nuevo vehículo");
        await PulsarAsync(cut, "Guardar");
        return cut;
    }

    private static Task PulsarAsync(IRenderedComponent<Vehiculos> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    private static DialogoConfirmacion Oferta(IRenderedComponent<Vehiculos> cut) =>
        cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Titulo == "¿Restaurar el vehículo eliminado?").Instance;

    [Fact]
    public async Task Al_confirmar_la_oferta_se_restaura_ese_Vehiculo_se_cierra_el_alta_y_se_recarga_la_lista()
    {
        var eliminado = Eliminado();
        var mediador = ConAltaRechazada(eliminado);
        var cut = await GuardarAltaAsync(mediador);

        Oferta(cut).Visible.Should().BeTrue();
        Oferta(cut).Mensaje.Should().Contain("«Furgoneta vieja» (Transit)").And.Contain("Montajes Ebro S.L.")
            .And.NotContain("no es la empresa elegida");
        mediador.Enviadas.OfType<RestaurarVehiculoCommand>().Should().BeEmpty("sin confirmar no se restaura nada");
        var consultas = ConsultasDeLista(mediador);

        await PulsarAsync(cut, "Restaurar");

        mediador.Enviadas.OfType<RestaurarVehiculoCommand>().Should().Equal(new RestaurarVehiculoCommand(eliminado.Id));
        cut.FindComponent<DrawerFormulario>().Instance.Visible.Should().BeFalse();
        ConsultasDeLista(mediador).Should().BeGreaterThan(consultas);
    }

    [Fact]
    public async Task Si_vuelve_con_otra_Empresa_se_avisa_antes_de_confirmar()
    {
        var cut = await GuardarAltaAsync(ConAltaRechazada(Eliminado(Guid.NewGuid(), "Grúas del Jalón S.L.")));

        Oferta(cut).Mensaje.Should().Contain("no es la empresa elegida").And.Contain("vuelve con Grúas del Jalón S.L.");
    }

    [Fact]
    public async Task Volver_al_formulario_no_restaura_y_deja_el_motivo_del_rechazo()
    {
        var mediador = ConAltaRechazada(Eliminado());
        var cut = await GuardarAltaAsync(mediador);

        await PulsarAsync(cut, "Volver al formulario");

        Oferta(cut).Visible.Should().BeFalse();
        cut.FindComponent<DrawerFormulario>().Instance.Visible.Should().BeTrue();
        cut.Find(".alerta-formulario").TextContent.Should().Be(MatriculaRechazada);
        mediador.Enviadas.OfType<RestaurarVehiculoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_nada_que_restaurar_se_queda_el_motivo_del_rechazo()
    {
        var cut = await GuardarAltaAsync(ConAltaRechazada(restaurable: null));

        Oferta(cut).Visible.Should().BeFalse();
        cut.Find(".alerta-formulario").TextContent.Should().Be(MatriculaRechazada);
    }

    [Fact]
    public async Task Otro_error_del_alta_no_pregunta_por_la_papelera()
    {
        var mediador = ConAltaRechazada(Eliminado(), codigo: "Vehiculo.EmpresaNoEncontrada");
        var cut = await GuardarAltaAsync(mediador);

        Oferta(cut).Visible.Should().BeFalse();
        mediador.Enviadas.OfType<ObtenerVehiculoRestaurableQuery>().Should().BeEmpty();
    }

    [Fact]
    public async Task Con_su_Empresa_tambien_eliminada_se_explica_y_no_se_ofrece()
    {
        var cut = await GuardarAltaAsync(ConAltaRechazada(Eliminado(nombreEmpleador: null)));

        Oferta(cut).Visible.Should().BeFalse();
        cut.Find(".alerta-formulario").TextContent.Should().Contain("primero la empresa y después el vehículo");
    }

    [Fact]
    public async Task Si_la_restauracion_falla_se_queda_en_el_formulario_con_el_motivo()
    {
        var mediador = ConAltaRechazada(
            Eliminado(), Result.Fallo(Error.Crear("Vehiculo.NoEncontrado", "No encontramos este vehículo eliminado.")));
        var cut = await GuardarAltaAsync(mediador);

        await PulsarAsync(cut, "Restaurar");

        cut.FindComponent<DrawerFormulario>().Instance.Visible.Should().BeTrue();
        Oferta(cut).Visible.Should().BeFalse();
        cut.Find(".alerta-formulario").TextContent.Should().Be("No encontramos este vehículo eliminado.");
    }
}
