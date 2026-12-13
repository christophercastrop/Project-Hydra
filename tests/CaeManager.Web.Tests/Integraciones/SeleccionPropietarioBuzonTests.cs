using CaeManager.Web.Features.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests.Integraciones;

/// <summary>
/// La elección de propietario que comparten Conexiones y el cajón «Añadir buzón» de Buzones: qué datos de formulario produce cada
/// elección y qué elecciones se excluyen. Quien autoriza y valida sigue siendo <c>ConectarMicrosoft365Endpoints</c>.
/// </summary>
public class SeleccionPropietarioBuzonTests
{
    private static readonly Guid ClienteId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid GestorId = Guid.Parse("66666666-7777-8888-9999-000000000000");

    [Fact]
    public void Sin_eleccion_no_hay_campos_de_propietario_que_enviar()
    {
        var seleccion = new SeleccionPropietarioBuzon();

        seleccion.EmpresaSeleccionadaId.Should().BeNull();
        seleccion.GestorPropietarioId.Should().BeNull();
        seleccion.BuzonCompartidoParaEnviar.Should().BeNull();
        seleccion.HayEleccion.Should().BeFalse();
    }

    [Fact]
    public void Con_una_Empresa_cliente_se_envia_su_identificador()
    {
        var seleccion = new SeleccionPropietarioBuzon();

        seleccion.SeleccionarCliente(ClienteId.ToString());

        seleccion.EmpresaSeleccionadaId.Should().Be(ClienteId);
        seleccion.GestorPropietarioId.Should().BeNull();
        seleccion.BuzonCompartidoParaEnviar.Should().BeNull();
        seleccion.HayEleccion.Should().BeTrue();
    }

    [Fact]
    public void Con_un_Gestor_CAE_se_envia_solo_su_identificador()
    {
        var seleccion = new SeleccionPropietarioBuzon();

        seleccion.SeleccionarGestorPropietario(GestorId.ToString());

        seleccion.GestorPropietarioId.Should().Be(GestorId);
        seleccion.EmpresaSeleccionadaId.Should().BeNull();
        seleccion.BuzonCompartidoParaEnviar.Should().BeNull();
        seleccion.HayEleccion.Should().BeTrue();
    }

    [Fact]
    public void Con_un_compartido_el_formulario_recibe_la_direccion_recortada()
    {
        var seleccion = new SeleccionPropietarioBuzon();

        seleccion.FijarBuzonCompartido("  cae+obra@empresa.test ");

        seleccion.BuzonCompartidoParaEnviar.Should().Be("cae+obra@empresa.test");
        seleccion.HayBuzonCompartido.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Un_compartido_en_blanco_no_cuenta_como_eleccion(string valor)
    {
        var seleccion = new SeleccionPropietarioBuzon();

        seleccion.FijarBuzonCompartido(valor);

        seleccion.HayEleccion.Should().BeFalse();
        seleccion.BuzonCompartidoParaEnviar.Should().BeNull();
    }

    [Fact]
    public void Elegir_un_Gestor_CAE_limpia_la_Empresa_cliente_y_al_reves()
    {
        var seleccion = new SeleccionPropietarioBuzon();
        seleccion.SeleccionarCliente(ClienteId.ToString());

        seleccion.SeleccionarGestorPropietario(GestorId.ToString());

        seleccion.EmpresaSeleccionadaId.Should().BeNull();
        seleccion.GestorPropietarioId.Should().Be(GestorId);

        seleccion.SeleccionarCliente(ClienteId.ToString());

        seleccion.GestorPropietarioId.Should().BeNull();
        seleccion.EmpresaSeleccionadaId.Should().Be(ClienteId);
    }

    [Fact]
    public void Escribir_un_compartido_limpia_el_Gestor_CAE()
    {
        var seleccion = new SeleccionPropietarioBuzon();
        seleccion.SeleccionarGestorPropietario(GestorId.ToString());

        seleccion.FijarBuzonCompartido("cae@empresa.test");

        seleccion.GestorPropietarioId.Should().BeNull();
        seleccion.BuzonCompartidoParaEnviar.Should().Be("cae@empresa.test");
    }

    /// <summary>
    /// Si una selección contiene ambos valores, el formulario los envía juntos y el endpoint rechaza la combinación.
    /// </summary>
    [Fact]
    public void Empresa_cliente_y_compartido_viajan_juntos_para_que_el_endpoint_los_rechace()
    {
        var seleccion = new SeleccionPropietarioBuzon();
        seleccion.SeleccionarCliente(ClienteId.ToString());

        seleccion.FijarBuzonCompartido("cae@empresa.test");

        seleccion.EmpresaSeleccionadaId.Should().Be(ClienteId);
        seleccion.BuzonCompartidoParaEnviar.Should().Be("cae@empresa.test");
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-es-un-guid")]
    public void Un_valor_que_no_es_un_Guid_deselecciona(string valor)
    {
        var seleccion = new SeleccionPropietarioBuzon();
        seleccion.SeleccionarCliente(ClienteId.ToString());
        seleccion.SeleccionarGestorPropietario(GestorId.ToString());

        seleccion.SeleccionarGestorPropietario(valor);
        seleccion.SeleccionarCliente(valor);

        seleccion.GestorPropietarioId.Should().BeNull();
        seleccion.EmpresaSeleccionadaId.Should().BeNull();
        seleccion.HayEleccion.Should().BeFalse();
    }

    [Fact]
    public void Limpiar_deja_la_seleccion_sin_eleccion()
    {
        var seleccion = new SeleccionPropietarioBuzon();
        seleccion.SeleccionarCliente(ClienteId.ToString());
        seleccion.FijarBuzonCompartido("cae@empresa.test");

        seleccion.Limpiar();

        seleccion.HayEleccion.Should().BeFalse();
        seleccion.BuzonCompartido.Should().BeEmpty();
        seleccion.BuzonCompartidoParaEnviar.Should().BeNull();
    }
}
