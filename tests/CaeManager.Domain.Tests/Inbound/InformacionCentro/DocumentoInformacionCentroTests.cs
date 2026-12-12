using CaeManager.Domain.Inbound.InformacionCentro;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.InformacionCentro;

public class DocumentoInformacionCentroTests
{
    private static readonly Guid Centro = Guid.NewGuid();
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly DateTime Ahora = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Hoy = new(2026, 12, 10);

    private static VersionInformacionCentro.ArchivoPublicado Archivo(char huella = 'a') =>
        new($"{Guid.NewGuid():N}/normas.pdf", "Normas de seguridad.pdf", new string(huella, 64));

    private static DocumentoInformacionCentro Publicar() => DocumentoInformacionCentro.Publicar(
        Centro, "  Normas de seguridad  ", TipoInformacionCentro.InformacionRiesgos, ModalidadAcuseInformacion.Firmado,
        Archivo(), Usuario, Ahora, Hoy);

    [Fact]
    public void Publicar_crea_la_primera_version_publicada_con_el_plazo_de_siete_dias()
    {
        var documento = Publicar();

        documento.Nombre.Should().Be("Normas de seguridad");
        documento.Versiones.Should().ContainSingle();
        var vigente = documento.VersionVigente;
        vigente.Numero.Should().Be(1);
        vigente.Estado.Should().Be(EstadoVersionInformacionCentro.Publicada);
        vigente.DocumentoId.Should().Be(documento.Id);
        vigente.Cambio.Should().BeNull();
        vigente.PlazoAcuseHasta.Should().Be(Hoy.AddDays(7), "D-14: el plazo del acuse es de 7 días");
        DocumentoInformacionCentro.PlazoAcuseDias.Should().Be(7);
    }

    [Fact]
    public void Una_version_nueva_sustituye_la_vigente_y_deja_una_sola_publicada()
    {
        var documento = Publicar();
        var primera = documento.VersionVigente;
        var versionAntes = documento.Version;

        var nueva = documento.PublicarVersion(Archivo('b'), "Nuevo punto de reunión", Usuario, Ahora.AddDays(3), Hoy.AddDays(3));

        nueva.Numero.Should().Be(2);
        documento.VersionVigente.Should().BeSameAs(nueva);
        primera.Estado.Should().Be(EstadoVersionInformacionCentro.Sustituida);
        primera.SustituidaEnUtc.Should().Be(Ahora.AddDays(3));
        nueva.PlazoAcuseHasta.Should().Be(Hoy.AddDays(10), "cada versión abre su propio plazo");
        documento.Versiones.Count(v => v.Estado == EstadoVersionInformacionCentro.Publicada).Should().Be(1);
        documento.Version.Should().NotBe(versionAntes, "el cambio vive en otra tabla y debe entrar en la concurrencia del documento");
    }

    [Fact]
    public void Una_huella_invalida_al_publicar_otra_version_conserva_la_vigente_y_el_token_de_concurrencia()
    {
        var documento = Publicar();
        var primera = documento.VersionVigente;
        var versionAntes = documento.Version;

        var publicar = () => documento.PublicarVersion(
            Archivo('g'), "Nuevo punto de reunión", Usuario, Ahora.AddDays(3), Hoy.AddDays(3));

        publicar.Should().Throw<ArgumentException>().WithParameterName("archivo");
        documento.Versiones.Should().ContainSingle();
        primera.Estado.Should().Be(EstadoVersionInformacionCentro.Publicada);
        primera.SustituidaEnUtc.Should().BeNull();
        documento.VersionVigente.Should().BeSameAs(primera);
        documento.Version.Should().Be(versionAntes);
    }

    [Fact]
    public void Una_version_nueva_exige_decir_que_cambia()
    {
        var documento = Publicar();

        var sinCambio = () => documento.PublicarVersion(Archivo('b'), " ", Usuario, Ahora, Hoy);

        sinCambio.Should().Throw<ArgumentException>();
        documento.Versiones.Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData("ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("abc")]
    public void La_huella_debe_ser_un_sha256_en_hexadecimal_minusculo(string huella)
    {
        var publicar = () => DocumentoInformacionCentro.Publicar(
            Centro, "Normas", TipoInformacionCentro.MedidasEmergencia, ModalidadAcuseInformacion.Leido,
            new VersionInformacionCentro.ArchivoPublicado("x/normas.pdf", "normas.pdf", huella), Usuario, Ahora, Hoy);

        publicar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Sin_Centro_sin_usuario_o_sin_nombre_no_se_publica()
    {
        var sinCentro = () => DocumentoInformacionCentro.Publicar(Guid.Empty, "Normas", TipoInformacionCentro.InstruccionesTitular,
            ModalidadAcuseInformacion.Firmado, Archivo(), Usuario, Ahora, Hoy);
        var sinUsuario = () => DocumentoInformacionCentro.Publicar(Centro, "Normas", TipoInformacionCentro.InstruccionesTitular,
            ModalidadAcuseInformacion.Firmado, Archivo(), Guid.Empty, Ahora, Hoy);
        var sinNombre = () => DocumentoInformacionCentro.Publicar(Centro, "  ", TipoInformacionCentro.InstruccionesTitular,
            ModalidadAcuseInformacion.Firmado, Archivo(), Usuario, Ahora, Hoy);

        sinCentro.Should().Throw<ArgumentException>();
        sinUsuario.Should().Throw<ArgumentException>();
        sinNombre.Should().Throw<ArgumentException>();
    }
}
