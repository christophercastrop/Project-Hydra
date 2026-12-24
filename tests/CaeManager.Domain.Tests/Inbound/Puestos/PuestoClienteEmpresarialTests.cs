using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Puestos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Puestos;

/// <summary>
/// Invariantes de los puestos propios de un Cliente empresarial y de su habilitación. Los puestos y los tipos de documento son
/// inventados.
/// </summary>
public class PuestoClienteEmpresarialTests
{
    private static readonly Guid Cliente = Guid.NewGuid();

    private static TipoDocumento Tipo(string nombre = "Documento de prueba", AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador) =>
        new(nombre, null, false, 0, ambito);

    private static IEnumerable<Guid> Pedidos(PuestoClienteEmpresarial puesto) =>
        puesto.Documentos.Where(d => d.Activo).Select(d => d.TipoDocumentoId);

    [Fact]
    public void Nace_con_nombre_y_ocupacion_limpios_y_sus_documentos_sin_repetir()
    {
        var tipo = Tipo();

        var puesto = new PuestoClienteEmpresarial(Cliente, "  Montaje  ", " 0011 ", [tipo, tipo]);

        puesto.ClienteEmpresarialId.Should().Be(Cliente);
        puesto.Nombre.Should().Be("Montaje");
        puesto.CodigoCno.Should().Be("0011", "es texto: el cero inicial se conserva");
        puesto.Documentos.Should().ContainSingle().Which.Should().Match<DocumentoPuestoClienteEmpresarial>(
            d => d.TipoDocumentoId == tipo.Id && d.PuestoId == puesto.Id && d.Activo);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void La_ocupacion_es_opcional(string? cno) =>
        new PuestoClienteEmpresarial(Cliente, "Montaje", cno, []).CodigoCno.Should().BeNull();

    [Theory]
    [InlineData("123")]
    [InlineData("12345")]
    [InlineData("12a4")]
    [InlineData("12 4")]
    [InlineData("١٢٣٤")]
    public void La_ocupacion_tiene_cuatro_cifras(string cno) =>
        FluentActions.Invoking(() => new PuestoClienteEmpresarial(Cliente, "Montaje", cno, []))
            .Should().Throw<ArgumentException>().WithMessage("*cuatro cifras*");

    [Fact]
    public void No_nace_sin_Cliente_ni_con_un_nombre_vacio_o_demasiado_largo()
    {
        FluentActions.Invoking(() => new PuestoClienteEmpresarial(Guid.Empty, "Montaje", null, [])).Should().Throw<ArgumentException>();
        foreach (var nombre in new[] { "", "   ", new string('a', PuestoClienteEmpresarial.LongitudMaximaNombre + 1) })
            FluentActions.Invoking(() => new PuestoClienteEmpresarial(Cliente, nombre, null, [])).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa)]
    [InlineData(AmbitoAplicacion.Vehiculo)]
    public void Solo_pide_documentos_de_Trabajador(AmbitoAplicacion ambito) =>
        FluentActions.Invoking(() => new PuestoClienteEmpresarial(Cliente, "Montaje", null, [Tipo(ambito: ambito)]))
            .Should().Throw<ArgumentException>();

    [Fact]
    public void Editar_desactiva_lo_que_falta_reactiva_lo_que_vuelve_y_renueva_la_version()
    {
        var (uno, dos) = (Tipo("Uno"), Tipo("Dos"));
        var puesto = new PuestoClienteEmpresarial(Cliente, "Montaje", "7121", [uno]);
        var version = puesto.Version;

        puesto.Editar("Montaje en altura", null, [dos]);

        puesto.Nombre.Should().Be("Montaje en altura");
        puesto.CodigoCno.Should().BeNull();
        Pedidos(puesto).Should().Equal(dos.Id);
        puesto.Documentos.Should().HaveCount(2, "quitar un documento no borra su fila");
        puesto.Version.Should().NotBe(version);

        puesto.Editar("Montaje en altura", null, [uno, dos]);

        Pedidos(puesto).Should().BeEquivalentTo([uno.Id, dos.Id]);
        puesto.Documentos.Should().HaveCount(2, "vuelve a usar la fila que había");
    }

    [Fact]
    public void Un_tipo_archivado_se_conserva_si_ya_se_pedia_pero_no_se_anade()
    {
        var (pedido, nuevo) = (Tipo("Ya pedido"), Tipo("Nuevo"));
        var puesto = new PuestoClienteEmpresarial(Cliente, "Montaje", null, [pedido]);
        pedido.Archivar(null);
        nuevo.Archivar(null);

        puesto.Editar("Montaje", null, [pedido]);
        Pedidos(puesto).Should().Equal(pedido.Id);

        var version = puesto.Version;
        FluentActions.Invoking(() => puesto.Editar("Otro nombre", "7121", [pedido, nuevo])).Should().Throw<ArgumentException>();
        puesto.Nombre.Should().Be("Montaje", "un documento no válido no deja el puesto a medias");
        puesto.CodigoCno.Should().BeNull();
        puesto.Version.Should().Be(version);
    }

    [Fact]
    public void La_habilitacion_apunta_a_un_solo_puesto_y_no_toca_el_catalogo()
    {
        var comun = PuestoCatalogo.Nuevo("montaje", "Montaje");
        var propio = new PuestoClienteEmpresarial(Cliente, "Montaje", null, []);

        var delCatalogo = HabilitacionPuestoClienteEmpresarial.DelCatalogo(Cliente, comun, habilitado: false);
        var delPropio = HabilitacionPuestoClienteEmpresarial.DelPropio(propio, habilitado: true);

        (delCatalogo.PuestoCatalogoId, delCatalogo.PuestoPropioId, delCatalogo.Habilitado).Should().Be((comun.Id, null, false));
        (delPropio.PuestoCatalogoId, delPropio.PuestoPropioId, delPropio.Habilitado).Should().Be((null, propio.Id, true));
        delPropio.ClienteEmpresarialId.Should().Be(Cliente);
        comun.Activo.Should().BeTrue();

        delCatalogo.Establecer(true);
        delCatalogo.Habilitado.Should().BeTrue();

        comun.Retirar();
        FluentActions.Invoking(() => HabilitacionPuestoClienteEmpresarial.DelCatalogo(Cliente, comun, true))
            .Should().Throw<InvalidOperationException>();
    }
}
