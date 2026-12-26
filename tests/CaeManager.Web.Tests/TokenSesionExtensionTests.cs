using CaeManager.Infrastructure.Autenticacion;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El credencial con el que la extensión de navegador se autentica.
///
/// <para>
/// Las ramas de parseo se prueban aparte del ciclo criptográfico porque
/// fallan hacia lados distintos: un token manipulado lo rechaza Data
/// Protection y se nota, pero una carga útil malformada que el parseo
/// ACEPTARA concedería acceso sin ningún síntoma. Un Guid vacío colándose
/// como <c>UsuarioId</c> es el caso que más caro sale y el que ningún test de
/// extremo a extremo llegaría a producir.
/// </para>
/// </summary>
public class TokenSesionExtensionTests
{
    private readonly IDataProtectionProvider _protector = new EphemeralDataProtectionProvider();

    private static readonly MarcasSesionOrigen Marcas = new(
        DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), DateTimeOffset.FromUnixTimeSeconds(1_800_000_300), TimeSpan.FromMinutes(30));

    private static readonly long Segundos = Marcas.Inicio.ToUnixTimeSeconds();

    [Fact]
    public void Un_token_emitido_se_lee_con_el_mismo_usuario_y_stamp()
    {
        var usuarioId = Guid.NewGuid();
        var sid = Guid.NewGuid();
        var token = TokenSesionExtension.Proteger(_protector, usuarioId, "STAMPBASE32", sid, Marcas, 1);

        var carga = TokenSesionExtension.Leer(_protector, token);

        carga.Should().NotBeNull();
        carga!.UsuarioId.Should().Be(usuarioId);
        carga.SecurityStamp.Should().Be("STAMPBASE32");
        carga.Sid.Should().Be(sid);
        carga.Marcas.Should().Be(Marcas, "las marcas de la sesión de origen viajan tal cual, al segundo");
        carga.GeneracionPolitica.Should().Be(1, "la generación de la política al emitir viaja tal cual");
    }

    /// <summary>
    /// #2294: el token sin la generación de la política, el de seis partes de #1891, no se admite, y una generación
    /// ilegible tampoco. Sin ella no habría con qué dejarlo vencido al subirla.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1.0")]
    [InlineData("99999999999")]
    public void Una_carga_util_sin_generacion_legible_se_rechaza(string generacion)
    {
        var usuarioId = Guid.NewGuid();
        var sid = Guid.NewGuid();

        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{Segundos}|30")
            .Should().BeNull("el formato de #1891, sin la generación");
        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{Segundos}|30|{generacion}")
            .Should().BeNull("generación ilegible");
        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{Segundos}|30|0")
            .Should().NotBeNull("discrimina: la misma carga con una generación legible se acepta");
    }

    /// <summary>
    /// Decisión del módulo para el relevo azul/verde (#2294): no se aceptan los dos formatos. Un token de seis partes
    /// emitido por la versión anterior lleva el mismo propósito de protector y se descifra sin error, así que es el
    /// parseo, y solo él, el que lo deja fuera; si lo admitiera, ese token escaparía a la revocación por generación.
    /// Se fabrica cifrado de verdad, como lo emitía la versión anterior, y no solo como cadena ya descifrada.
    /// </summary>
    [Fact]
    public void Un_token_cifrado_del_formato_anterior_se_rechaza_al_leerlo()
    {
        var usuarioId = Guid.NewGuid();
        var sid = Guid.NewGuid();
        // El propósito es privado en TokenSesionExtension y no cambió con la generación: se repite aquí a propósito.
        var protectorAnterior = _protector.CreateProtector("CaeManager.Extension.Sesion.v1").ToTimeLimitedDataProtector();
        var cargaAnterior = $"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{Segundos}|30";

        TokenSesionExtension.Leer(_protector, protectorAnterior.Protect(cargaAnterior, TimeSpan.FromHours(1)))
            .Should().BeNull("el formato de seis partes no vale en la versión nueva, ni durante el relevo");
        TokenSesionExtension.Leer(_protector, protectorAnterior.Protect(cargaAnterior + "|0", TimeSpan.FromHours(1)))
            .Should().NotBeNull("discrimina: el mismo protector con la carga de siete partes se lee");
    }

    [Fact]
    public void Emitir_con_una_generacion_negativa_no_esta_permitido()
    {
        var emitir = () => TokenSesionExtension.Proteger(_protector, Guid.NewGuid(), "STAMP", Guid.NewGuid(), Marcas, -1);

        emitir.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Un_token_de_otro_proveedor_de_claves_no_se_lee()
    {
        var token = TokenSesionExtension.Proteger(_protector, Guid.NewGuid(), "STAMP", Guid.NewGuid(), Marcas, 0);

        // Otro proveedor efímero = otras claves, como tras rotarlas.
        TokenSesionExtension.Leer(new EphemeralDataProtectionProvider(), token).Should().BeNull();
    }

    [Fact]
    public void Un_texto_que_no_es_un_token_no_se_lee()
    {
        TokenSesionExtension.Leer(_protector, "esto-no-es-un-token").Should().BeNull();
    }

    [Fact]
    public void Emitir_sin_security_stamp_no_esta_permitido()
    {
        // Sin stamp no habría con qué revocar el token después.
        var emitir = () => TokenSesionExtension.Proteger(_protector, Guid.NewGuid(), "   ", Guid.NewGuid(), Marcas, 0);

        emitir.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("solo-una-parte")]
    [InlineData("a|b|c")]
    [InlineData("no-es-un-guid|STAMP")]
    [InlineData("00000000000000000000000000000000|STAMP")]
    [InlineData("|STAMP")]
    public void Una_carga_util_malformada_se_rechaza(string cargaUtil)
    {
        TokenSesionExtension.ParsearCargaUtil(cargaUtil).Should().BeNull();
    }

    [Fact]
    public void Un_token_anterior_sin_sid_se_rechaza()
    {
        var protector = _protector.CreateProtector("CaeManager.Extension.Sesion.v1").ToTimeLimitedDataProtector();
        var token = protector.Protect($"{Guid.NewGuid():N}|STAMP", TimeSpan.FromHours(8));
        TokenSesionExtension.Leer(_protector, token).Should().BeNull();
        TokenSesionExtension.ParsearCargaUtil($"{Guid.NewGuid():N}|STAMP|{Guid.Empty:N}|{Segundos}|{Segundos}|30|0").Should().BeNull();
    }

    [Fact]
    public void Una_carga_util_sin_stamp_se_rechaza()
    {
        TokenSesionExtension.ParsearCargaUtil($"{Guid.NewGuid():N}|   |{Guid.NewGuid():N}|{Segundos}|{Segundos}|30|0").Should().BeNull();
    }

    [Fact]
    public void Una_carga_util_valida_se_acepta()
    {
        // Discrimina: si el parseo rechazara todo, los casos de arriba
        // pasarían igual y no probarían nada.
        var usuarioId = Guid.NewGuid();
        var sid = Guid.NewGuid();

        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{Segundos + 60}|30|7")
            .Should().BeEquivalentTo(new CargaUtilTokenExtension(
                usuarioId, "STAMP", sid, new MarcasSesionOrigen(Marcas.Inicio, Marcas.Inicio.AddSeconds(60), TimeSpan.FromMinutes(30)), 7));
    }

    /// <summary>
    /// Issue #1891: el token emitido antes de llevar las marcas de la sesión de origen no se admite, y una marca
    /// ilegible tampoco. Sin ellas no habría con qué aplicar el tope ni la inactividad de esa sesión.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("1e3")]
    [InlineData(" 12")]
    [InlineData("999999999999999999")]
    public void Una_carga_util_sin_marcas_legibles_se_rechaza(string marca)
    {
        var usuarioId = Guid.NewGuid();
        var sid = Guid.NewGuid();

        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}").Should().BeNull("el formato anterior, sin marcas");
        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}").Should().BeNull("una sola marca");
        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{Segundos}").Should().BeNull("sin el plazo al emitir");
        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{marca}|{Segundos}|30|0").Should().BeNull("inicio ilegible");
        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{marca}|30|0").Should().BeNull("interacción ilegible");
        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{Segundos}|{marca}|0").Should().BeNull("plazo ilegible");
        TokenSesionExtension.ParsearCargaUtil($"{usuarioId:N}|STAMP|{sid:N}|{Segundos}|{Segundos}|30|0|0").Should().BeNull("una parte de más");
    }

    /// <summary>El plazo al emitir solo se admite dentro del rango del ajuste del Tenant, al leer y al emitir.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(31)]
    [InlineData(480)]
    public void Un_plazo_al_emitir_fuera_de_rango_no_se_admite(int minutos)
    {
        TokenSesionExtension.ParsearCargaUtil($"{Guid.NewGuid():N}|STAMP|{Guid.NewGuid():N}|{Segundos}|{Segundos}|{minutos}|0")
            .Should().BeNull();
        var emitir = () => TokenSesionExtension.Proteger(
            _protector, Guid.NewGuid(), "STAMP", Guid.NewGuid(), Marcas with { PlazoInactividad = TimeSpan.FromMinutes(minutos) }, 0);
        emitir.Should().Throw<ArgumentException>();
    }
}
