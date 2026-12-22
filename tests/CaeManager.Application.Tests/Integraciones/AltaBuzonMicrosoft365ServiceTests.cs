using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

public class AltaBuzonMicrosoft365ServiceTests
{
    /// <summary>El «tid» del token del canje, tal como lo deja Microsoft365GraphClient (en mayúsculas para probar la normalización).</summary>
    private const string DirectorioDeLaSesion = "AABBCCDD-0000-1111-2222-333344445555";

    private static readonly TokensGraphDto TokensDelegados = new("token-delegado", "refresh-delegado", DateTime.UtcNow.AddHours(1), DirectorioDeLaSesion);

    private static (AltaBuzonMicrosoft365Service Servicio, Microsoft365GraphClientFalso Graph) Crear()
    {
        var graph = new Microsoft365GraphClientFalso { BuzonEmailPropio = "gestora@operador.test" };
        return (new AltaBuzonMicrosoft365Service(graph), graph);
    }

    [Fact]
    public async Task El_buzon_propio_se_abre_con_el_token_delegado_y_guarda_su_refresh_token()
    {
        var (servicio, graph) = Crear();

        var resultado = await servicio.PrepararAsync(TokensDelegados, buzonCompartido: null, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(new BuzonMicrosoft365Preparado(
            "gestora@operador.test", "token-delegado", "refresh-delegado", null, "inbox-propio"));
        graph.TokensDeIdentidad.Should().Equal("token-delegado");
        graph.DirectoriosConTokenDeAplicacion.Should().BeEmpty();
    }

    [Fact]
    public async Task Escribir_la_propia_direccion_en_el_campo_del_compartido_conecta_el_buzon_propio()
    {
        var (servicio, graph) = Crear();

        var resultado = await servicio.PrepararAsync(TokensDelegados, "GESTORA@operador.test", CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.RefreshToken.Should().Be("refresh-delegado");
        resultado.Valor.DirectorioEntraId.Should().BeNull();
        graph.DirectoriosConTokenDeAplicacion.Should().BeEmpty();
        graph.BuzonesUsados.Should().OnlyContain(b => !b.EsCompartido);
    }

    [Fact]
    public async Task El_compartido_usa_el_directorio_de_la_sesion_y_el_token_de_aplicacion_y_no_guarda_el_refresh_token()
    {
        var (servicio, graph) = Crear();
        // Lo que devuelva el canje en el cliente falso no cuenta: el directorio es el del DTO del canje que recibe el alta.
        graph.DirectorioDevuelto = "99999999-0000-1111-2222-333344445555";
        graph.IdentidadesPorDireccion["cae@operador.test"] = "inbox-compartido";

        var resultado = await servicio.PrepararAsync(TokensDelegados, "cae@operador.test", CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(new BuzonMicrosoft365Preparado(
            "cae@operador.test", "token-aplicacion-falso", null, "aabbccdd-0000-1111-2222-333344445555", "inbox-compartido"));
        graph.DirectoriosConTokenDeAplicacion.Should().Equal("aabbccdd-0000-1111-2222-333344445555");

        // La sonda de identidad del compartido va con el token de aplicación, nunca con el de la persona.
        graph.TokensDeIdentidad.Should().Equal("token-aplicacion-falso");
        graph.BuzonesUsados.Should().ContainSingle(b => b.EsCompartido && b.Direccion == "cae@operador.test");
    }

    /// <summary>
    /// Sin un «tid» válido en el token del canje no hay compartido: el directorio no se adivina ni se toma de otro
    /// sitio (navegador, «state», query), y no se pide ningún token de aplicación.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-es-un-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Sin_un_directorio_valido_en_el_canje_no_se_da_de_alta_el_compartido(string? directorio)
    {
        var (servicio, graph) = Crear();

        var resultado = await servicio.PrepararAsync(TokensDelegados with { DirectorioEntraId = directorio }, "cae@operador.test", CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorAutenticacion);
        graph.DirectoriosConTokenDeAplicacion.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_compartido_fuera_del_ambito_de_Exchange_no_se_da_de_alta()
    {
        var (servicio, graph) = Crear();
        graph.ErrorIdentidadBuzon = Error.Crear(CodigosErrorMicrosoft365.SinAccesoBuzon, "403");

        var resultado = await servicio.PrepararAsync(TokensDelegados, "ajeno@operador.test", CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorSinAccesoCompartido);
    }

    [Fact]
    public async Task Un_fallo_transitorio_de_la_sonda_del_compartido_no_se_presenta_como_falta_de_acceso()
    {
        var (servicio, graph) = Crear();
        graph.ErrorIdentidadBuzon = Error.Crear("Integraciones.Microsoft365.TiempoAgotado", "timeout");

        var resultado = await servicio.PrepararAsync(TokensDelegados, "cae@operador.test", CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorAutenticacion);
    }

    [Fact]
    public async Task Sin_token_de_aplicacion_no_hay_sonda_ni_alta()
    {
        var (servicio, graph) = Crear();
        graph.FallaTokenAplicacion = true;

        var resultado = await servicio.PrepararAsync(TokensDelegados, "cae@operador.test", CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorSinAccesoCompartido);
        graph.TokensDeIdentidad.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_tiempo_agotado_al_pedir_el_token_de_aplicacion_no_se_presenta_como_falta_de_acceso()
    {
        var (servicio, graph) = Crear();
        graph.ErrorTokenAplicacion = Error.Crear(CodigosErrorMicrosoft365.TiempoAgotado, "timeout");

        var resultado = await servicio.PrepararAsync(TokensDelegados, "cae@operador.test", CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorAutenticacion);
        graph.TokensDeIdentidad.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_de_la_identidad_del_buzon_propio_no_da_de_alta()
    {
        var (servicio, graph) = Crear();
        graph.ErrorIdentidadBuzon = Error.Crear("Integraciones.Microsoft365.ErrorApi", "500");

        var resultado = await servicio.PrepararAsync(TokensDelegados, buzonCompartido: null, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorAutenticacion);
    }

    /// <summary>
    /// El perfil (<c>/me</c>) responde 401/403 con el token delegado: Microsoft no concedió los permisos. Se distingue por el
    /// código del fallo (que sale del estado HTTP), nunca por su texto; cualquier otro fallo del perfil sigue siendo genérico.
    /// </summary>
    [Fact]
    public async Task Un_perfil_que_Microsoft_niega_con_401_o_403_se_explica_como_permisos_no_concedidos()
    {
        var (servicio, graph) = Crear();
        graph.ErrorBuzonEmail = Error.Crear(CodigosErrorMicrosoft365.SinPermisosDelegados, "texto cualquiera");

        var resultado = await servicio.PrepararAsync(TokensDelegados, buzonCompartido: null, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorSinPermisos);
        graph.BuzonesUsados.Should().BeEmpty("sin perfil no se llega a abrir el buzón");
    }

    [Fact]
    public async Task Un_perfil_que_falla_por_otra_causa_no_se_presenta_como_falta_de_permisos()
    {
        var (servicio, graph) = Crear();
        graph.ErrorBuzonEmail = Error.Crear("Integraciones.Microsoft365.ErrorApi", "Microsoft no concedió los permisos necesarios.");

        var resultado = await servicio.PrepararAsync(TokensDelegados, buzonCompartido: null, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorAutenticacion, "el texto no clasifica: solo el código");
    }

    /// <summary>Una cuenta sin buzón de Exchange Online (404 MailboxNotEnabledForRESTAPI) se explica aparte del resto de fallos de identidad.</summary>
    [Fact]
    public async Task Una_cuenta_sin_buzon_de_Exchange_Online_se_explica_aparte()
    {
        var (servicio, graph) = Crear();
        graph.ErrorIdentidadBuzon = Error.Crear(CodigosErrorMicrosoft365.SinBuzonExchange, "texto cualquiera");

        var resultado = await servicio.PrepararAsync(TokensDelegados, buzonCompartido: null, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorSinBuzonExchange);
    }

    [Fact]
    public async Task Un_404_de_buzon_en_un_compartido_sigue_siendo_sin_acceso_al_compartido()
    {
        var (servicio, graph) = Crear();
        graph.ErrorIdentidadBuzon = Error.Crear(CodigosErrorMicrosoft365.SinBuzonExchange, "texto cualquiera");

        var resultado = await servicio.PrepararAsync(TokensDelegados, "cae@operador.test", CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AltaBuzonMicrosoft365Service.ErrorSinAccesoCompartido);
    }
}
