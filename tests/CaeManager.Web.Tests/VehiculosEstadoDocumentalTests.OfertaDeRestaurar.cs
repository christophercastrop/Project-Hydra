using Bunit;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculoRestaurable;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Vehiculos.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>El alta con la matrícula de un Vehículo eliminado ofrece restaurarlo, sin restaurar nada hasta confirmarlo.</summary>
public partial class VehiculosEstadoDocumentalTests
{
    private const string MatriculaRechazada = "La matrícula ya consta.";

    private static MediadorFalso ConAltaRechazada(VehiculoRestaurableDto? restaurable, Result? restauracion = null, string codigo = "Vehiculo.MatriculaDuplicada",
        Func<object, Task>? espera = null) => new()
        {
            AltaSinElegirEmpleador = true,
            Almacen = { Vehiculo("Camión grúa") },
            Alta = Result.Fallo<Guid>(Error.Crear(codigo, MatriculaRechazada)),
            Restaurable = restaurable,
            Espera = espera,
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
    public async Task Volver_al_formulario_no_restaura_y_dice_como_volver_a_la_oferta()
    {
        var mediador = ConAltaRechazada(Eliminado());
        var cut = await GuardarAltaAsync(mediador);

        await PulsarAsync(cut, "Volver al formulario");

        Oferta(cut).Visible.Should().BeFalse();
        cut.FindComponent<DrawerFormulario>().Instance.Visible.Should().BeTrue();
        cut.Find(".alerta-formulario").TextContent.Should().Contain("«Furgoneta vieja»").And.Contain("Pulsa «Guardar» otra vez");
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

    /// <summary>Los campos siguen editables durante el envío: se ofrece el Vehículo de la matrícula que se rechazó.</summary>
    [Fact]
    public async Task La_oferta_es_de_la_matricula_enviada_aunque_el_campo_cambie_durante_el_envio()
    {
        var respuesta = new TaskCompletionSource();
        var mediador = ConAltaRechazada(Eliminado(), espera: p => p is CrearVehiculoCommand ? respuesta.Task : Task.CompletedTask);
        var cut = Renderizar(mediador);
        await PulsarAsync(cut, "+ Nuevo vehículo");
        await EscribirMatriculaAsync(cut, "1234ABC");
        var guardado = PulsarAsync(cut, "Guardar");
        await EscribirMatriculaAsync(cut, "5678DEF");

        respuesta.SetResult();
        await guardado;

        mediador.Enviadas.OfType<CrearVehiculoCommand>().Single().NumeroPlaca.Should().Be("1234ABC");
        mediador.Enviadas.OfType<ObtenerVehiculoRestaurableQuery>().Single().NumeroPlaca.Should().Be("1234ABC");
    }

    [Fact]
    public async Task Al_cerrar_el_alta_se_cierra_tambien_la_oferta()
    {
        var cut = await GuardarAltaAsync(ConAltaRechazada(Eliminado()));

        await CerrarAltaAsync(cut);

        Oferta(cut).Visible.Should().BeFalse();
    }

    [Fact]
    public async Task Un_rechazo_que_llega_con_el_alta_ya_cerrada_no_abre_la_oferta()
    {
        var respuesta = new TaskCompletionSource();
        var cut = Renderizar(ConAltaRechazada(
            Eliminado(), espera: p => p is ObtenerVehiculoRestaurableQuery ? respuesta.Task : Task.CompletedTask));
        await PulsarAsync(cut, "+ Nuevo vehículo");
        var guardado = PulsarAsync(cut, "Guardar");
        await CerrarAltaAsync(cut);

        respuesta.SetResult();
        await guardado;

        Oferta(cut).Visible.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_restauracion_que_termina_tarde_no_toca_el_alta_abierta_despues(bool exito)
    {
        const string motivo = "No encontramos este vehículo eliminado.";
        var respuesta = new TaskCompletionSource();
        var mediador = ConAltaRechazada(
            Eliminado(), exito ? null : Result.Fallo(Error.Crear("Vehiculo.NoEncontrado", motivo)),
            espera: p => p is RestaurarVehiculoCommand ? respuesta.Task : Task.CompletedTask);
        var cut = await GuardarAltaAsync(mediador);
        var restauracion = PulsarAsync(cut, "Restaurar");
        await CerrarAltaAsync(cut);
        await PulsarAsync(cut, "+ Nuevo vehículo");

        respuesta.SetResult();
        await restauracion;

        cut.FindComponent<DrawerFormulario>().Instance.Visible.Should().BeTrue();
        cut.FindAll(".alerta-formulario").Should().BeEmpty();
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be(exito ? "Vehículo restaurado correctamente." : motivo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_restauracion_que_termina_con_la_oferta_ya_cerrada_no_toca_el_formulario(bool exito)
    {
        var respuesta = new TaskCompletionSource();
        var cut = await GuardarAltaAsync(ConAltaRechazada(
            Eliminado(), exito ? null : Result.Fallo(Error.Crear("Vehiculo.NoEncontrado", "Ya no está.")),
            espera: p => p is RestaurarVehiculoCommand ? respuesta.Task : Task.CompletedTask));
        var restauracion = PulsarAsync(cut, "Restaurar");
        await cut.InvokeAsync(() => Oferta(cut).VisibleChanged.InvokeAsync(false));
        await EscribirMatriculaAsync(cut, "5678DEF");
        var aviso = cut.Find(".alerta-formulario").TextContent;

        respuesta.SetResult();
        await restauracion;

        cut.FindComponent<DrawerFormulario>().Instance.Visible.Should().BeTrue();
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Matrícula").Instance.Valor.Should().Be("5678DEF");
        cut.Find(".alerta-formulario").TextContent.Should().Be(aviso);
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle();
    }

    private static Task CerrarAltaAsync(IRenderedComponent<Vehiculos> cut) =>
        cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));

    private static Task EscribirMatriculaAsync(IRenderedComponent<Vehiculos> cut, string matricula)
    {
        var campo = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Matrícula").Instance;
        return cut.InvokeAsync(() => campo.ValorChanged.InvokeAsync(matricula));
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
