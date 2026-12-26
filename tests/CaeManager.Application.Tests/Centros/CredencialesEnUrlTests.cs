using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Commands.CrearCanalGestion;
using CaeManager.Application.Centros.Commands.EditarCanalGestion;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// Una dirección que pueda llevar usuario o contraseña ni se guarda ni sale en la lectura, y editar el canal sin verla no la pierde.
/// </summary>
public class CredencialesEnUrlTests
{
    private const string ConCredenciales = "https://marta:s3creto@plataforma.test/acceso?centro=1";
    private const string Limpia = "https://plataforma.test/acceso?centro=1";
    private static readonly string DemasiadoLarga =
        ConCredenciales + new string('a', CanalGestionDocumental.LongitudMaximaUrlAcceso);

    [Theory]
    [InlineData("https://marta:123#ve@portal.test")]
    [InlineData("https://marta@empresa.test:cla#ve@portal.test")]
    [InlineData("https://marta:2026/clave@portal.test")]
    [InlineData("https://https://marta:clave@portal.test")]
    [InlineData("https://portal.test/login?usuario=marta&password=secreto")]
    [InlineData("https://marta:cl#ave@portal.test/correo/ana@empresa.test")]
    [InlineData(ConCredenciales)]
    [InlineData("https:\\\\marta:s3creto@portal.test")]
    // Legítima, y se oculta igual: distinguirla exigiría interpretar la dirección.
    [InlineData("https://portal.test/correo/ana@empresa.test")]
    [InlineData("https://marta%3As3creto%40portal.test")]
    [InlineData("https://portal.test/#/entrar?Contrase%C3%B1a=s3creto")]
    [InlineData("https://portal.test/?a=1&contraseña=s3creto")]
    [InlineData("https://portal.test/?volver=%2Finicio%3Faccess_token%3Dabc")]
    [InlineData("https://portal.test/?pass%2577ord=s3creto")]
    [InlineData("https://portal.test/#token=abc")]
    [InlineData("https://portal.test/?PIN=1234")]
    [InlineData("https://portal.test/a;user_name=marta")]
    [InlineData("https://portal.test/?pw=")]
    [InlineData("https://portal.test/?login%5Bpw%5D=abc")]
    [InlineData("https://portal.test/?contrase%F1a=abc")]
    [InlineData("https://portal.test/inicio;jsessionid=abc")]
    [InlineData("https://portal.test/?a=1,password=x")]
    [InlineData("https://portal.test/?a=1,pin=1234")]
    [InlineData("https://portal.test/?q=password=x")]
    [InlineData("https://portal.test/?q=x+password=y")]
    [InlineData("https://portal.test/?a=1+usuario=marta")]
    [InlineData("https://portal.test/?a=valor+usuario=marta")]
    [InlineData("https://portal.test/?ctl00%24MainContent%24txtUsuario=marta")]
    [InlineData("https://portal.test/?auth%5Fkey=abc")]
    [InlineData("https://portal.test/?volver=%2Finicio%3Fprivate%2Dkey%3Dabc")]
    [InlineData("https://portal.test/#userKey=abc")]
    [InlineData("https://portal.test/?a=1,authkey=abc")]
    public void Una_direccion_que_puede_llevar_credenciales_se_oculta_entera(string url)
    {
        CredencialesEnUrl.Contiene(url).Should().BeTrue();
        CredencialesEnUrl.Visible(url).Should().BeNull("no se recorta ni se reconstruye");
    }

    [Theory]
    [InlineData(Limpia)]
    [InlineData("https://plataforma.test:8443/x?centro=1#inicio")]
    [InlineData("https://usuarios.plataforma.test/login/clave?opinion=1&shopping=2")]
    [InlineData("https://plataforma.test/100%/x?ruta=%2Fa%20b")]
    [InlineData("https://plataforma.test/?orden=clave,pagina=2")]
    [InlineData("https://plataforma.test/?firma=abcPw==")]
    [InlineData("plataforma.test")]
    [InlineData("")]
    [InlineData(null)]
    public void Sin_marcas_de_credencial_sale_igual(string? url)
    {
        CredencialesEnUrl.Contiene(url).Should().BeFalse();
        CredencialesEnUrl.Visible(url).Should().Be(url);
    }

    /// <summary>
    /// Nombres de parámetro que se detectan y nombres corrientes que no. Los de la segunda columna llevan dentro, casi todos, un
    /// trozo de los de la primera. <c>claveEmpresa</c> y <c>pinCentro</c> son ambiguos y se ocultan a propósito.
    /// </summary>
    [Theory]
    [InlineData("password", "userLanguage")]
    [InlineData("passwd", "secretaria")]
    [InlineData("pwd", "byPass")]
    [InlineData("pswd", "bypass")]
    [InlineData("psw", "compass")]
    [InlineData("pw", "mapCompass")]
    [InlineData("pass1", "idioma")]
    [InlineData("txtPass", "centro")]
    [InlineData("txtpass", "empresa")]
    [InlineData("txtPIN", "expediente")]
    [InlineData("login[pass]", "keyword")]
    [InlineData("login[pin]", "author")]
    [InlineData("txtPin", "passport")]
    [InlineData("passcode", "passenger")]
    [InlineData("passphrase", "tokenizer")]
    [InlineData("contraseña", "pinar")]
    [InlineData("contrasenya", "opinion")]
    [InlineData("Clave_Acceso", "shopping")]
    [InlineData("clau", "clausula")]
    [InlineData("access_token", "secretario")]
    [InlineData("accesstoken", "userId2Language")]
    [InlineData("clientsecret", "usuarios")]
    [InlineData("x-api-key", "loginUrl")]
    [InlineData("session id", "sessionLanguage")]
    [InlineData("userpassword", "usuariosActivos")]
    [InlineData("credencial", "acreditacion")]
    [InlineData("credential", "autor")]
    [InlineData("txtUsr", "authority")]
    [InlineData("usu", "trabajador")]
    [InlineData("uid", "provincia")]
    [InlineData("login", "formulario")]
    [InlineData("username", "nombreCentro")]
    [InlineData("nombreUsuario", "nombre")]
    [InlineData("loginForm[username]", "idCentro")]
    [InlineData("mypassword", "user_language")]
    [InlineData("oldpassword", "userType")]
    [InlineData("confirmpassword", "tipoUsuario")]
    [InlineData("usuariopassword", "ordenar+por+usuario")]
    [InlineData("passwordusuario", "ordenar%20por%20usuario")]
    [InlineData("userpasswd", "filtro[usuario]")]
    [InlineData("miclave", "enclave")]
    [InlineData("clavesecreta", "autoclave")]
    [InlineData("nuevaclave", "conclave")]
    [InlineData("cftoken", "tokenizado")]
    [InlineData("j_username", "jornada")]
    [InlineData("ctl00$txtUsuario", "ctl00$ddlCentro")]
    [InlineData("ctl00$MainContent$txtUsuario", "ctl00$MainContent$ddlTipoUsuario")]
    [InlineData("user+name", "nombre+centro")]
    [InlineData("tokenid", "contraste")]
    [InlineData("accesstokenid", "valor+usuario")]
    [InlineData("claveEmpresa", "clavel")]
    [InlineData("pinCentro", "pintura")]
    [InlineData("authkey", "authorKey")]
    [InlineData("auth_key", "authKeyboard")]
    [InlineData("x-auth-key", "keyAuthor")]
    [InlineData("AUTH_KEY", "primaryKey")]
    [InlineData("txtAuthKey", "sortKey")]
    [InlineData("privatekey", "publicKey")]
    [InlineData("private-key", "privateKeyword")]
    [InlineData("privateKeyId", "privateKind")]
    [InlineData("userkey", "userKeyboard")]
    [InlineData("userKey", "keyUser")]
    [InlineData("user_key", "userKind")]
    [InlineData("USER-KEY", "monkey")]
    [InlineData("subscription-key", "subscriptionKind")]
    [InlineData("subscriptionkey", "subscriptionId")]
    public void Los_nombres_de_credencial_se_distinguen_de_los_corrientes(string deCredencial, string corriente)
    {
        CredencialesEnUrl.Contiene($"https://portal.test/?{deCredencial}=x").Should().BeTrue(deCredencial);
        CredencialesEnUrl.Contiene($"https://portal.test/?{corriente}=x").Should().BeFalse(corriente);
    }

    /// <summary>Un texto que <c>Normalize</c> no admite no puede hacer fallar la validación.</summary>
    [Fact]
    public void Un_nombre_con_caracteres_no_validos_no_impide_mirarlo()
    {
        CredencialesEnUrl.Contiene("https://portal.test/?\ud800password\uffff=x").Should().BeTrue();
        CredencialesEnUrl.Contiene("https://portal.test/?\ud800centro\uffff=x").Should().BeFalse();
    }

    /// <summary>Cada «25» es una vuelta más de descodificación. Pasado el tope no se sabe qué hay debajo, y se oculta.</summary>
    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(150, true)]
    public void Una_direccion_codificada_mas_veces_que_el_tope_se_oculta(int capas, bool oculta)
    {
        var url = $"https://plataforma.test/a%{string.Concat(Enumerable.Repeat("25", capas))}20b";

        CredencialesEnUrl.Contiene(url).Should().Be(oculta);
    }

    [Theory]
    [InlineData(ConCredenciales, true, null, true)]
    [InlineData(Limpia, true, Limpia, false)]
    [InlineData(null, true, null, false)]
    [InlineData(ConCredenciales, false, null, false)]
    public async Task La_lectura_de_canales_dice_que_hay_una_direccion_oculta_solo_a_quien_gestiona_el_Centro(
        string? guardada, bool gestiona, string? devuelta, bool oculta)
    {
        var centros = new CentrosQueryContextFalso();
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta norte");
        centros.ListaCentros.Add(centro);
        centros.ListaCanalesGestionDocumental.Add(
            CanalGestionDocumental.DePlataforma(centro.Id, "Acceso", Guid.NewGuid(), guardada, null, null));
        var alcance = gestiona
            ? new AlcanceDatosServiceFalso(tieneAccesoTotal: true)
            : new AlcanceDatosServiceFalso(
                tieneAccesoTotal: false, centroIdsVisibles: [centro.Id], centroIdsParaGestion: []);
        var handler = new ObtenerCanalesGestionDeCentroQueryHandler(
            centros, new ProveedoresPlataformaCaeQueryContextFalso(), alcance, new CaeManager.Application.Documentos.Acreditacion.AcreditacionesDelCanalService(new CaeManager.Application.Tests.Documentos.DocumentosQueryContextFalso(), new CaeManager.Application.Tests.Documentos.AcreditacionDocumentoPlataformaRepositorioFalso()));

        var canal = (await handler.Handle(new(centro.Id), CancellationToken.None)).Should().ContainSingle().Subject;

        canal.UrlAcceso.Should().Be(devuelta);
        canal.UrlAccesoOculta.Should().Be(oculta);
    }

    [Theory]
    [InlineData(ConCredenciales, true)]
    [InlineData("https://portal.test/login?usuario=marta&password=secreto", true)]
    [InlineData(Limpia, false)]
    public void Crear_y_editar_un_canal_rechazan_la_direccion_con_credenciales(string url, bool rechazada)
    {
        var alta = new CrearCanalGestionCommandValidator().Validate(new CrearCanalGestionCommand(
            Guid.NewGuid(), TipoCanalGestion.Plataforma, "Acceso", Guid.NewGuid(), url, null, null, null, null, null));
        var edicion = new EditarCanalGestionCommandValidator().Validate(new EditarCanalGestionCommand(
            Guid.NewGuid(), "Acceso", Guid.NewGuid(), url, null, null, null, CambiarUrlAcceso: true));

        alta.Errors.Any(e => e.PropertyName == "UrlAcceso").Should().Be(rechazada);
        edicion.Errors.Any(e => e.PropertyName == "UrlAcceso").Should().Be(rechazada);
    }

    /// <summary>La dirección recibida no se usa sin <c>CambiarUrlAcceso</c>, así que tampoco puede impedir guardar lo demás.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Editar_solo_valida_la_direccion_si_se_cambia(bool cambiar)
    {
        foreach (var url in new[] { DemasiadoLarga, ConCredenciales })
        {
            var resultado = new EditarCanalGestionCommandValidator().Validate(new EditarCanalGestionCommand(
                Guid.NewGuid(), "Acceso", Guid.NewGuid(), url, null, null, null, CambiarUrlAcceso: cambiar));

            resultado.IsValid.Should().Be(!cambiar);
        }
    }

    /// <summary>Lleva también credenciales: si se mirara igualmente, saldría un segundo error.</summary>
    [Fact]
    public void Una_direccion_demasiado_larga_se_rechaza_por_su_longitud_sin_mirar_si_lleva_credenciales()
    {
        CredencialesEnUrl.Contiene(DemasiadoLarga).Should().BeTrue("control");
        var edicion = new EditarCanalGestionCommandValidator().Validate(new EditarCanalGestionCommand(
            Guid.NewGuid(), "Acceso", Guid.NewGuid(), DemasiadoLarga, null, null, null, CambiarUrlAcceso: true));
        edicion.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be("MaximumLengthValidator");

        foreach (var tipo in new[] { TipoCanalGestion.Plataforma, TipoCanalGestion.Email })
        {
            var alta = new CrearCanalGestionCommandValidator().Validate(new CrearCanalGestionCommand(
                Guid.NewGuid(), tipo, "Acceso", Guid.NewGuid(), DemasiadoLarga, null, null, "cae@ejemplo.test", null, null));
            alta.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be("MaximumLengthValidator");
        }
    }

    [Theory]
    [InlineData(false, null, ConCredenciales)]
    [InlineData(true, Limpia, Limpia)]
    [InlineData(true, null, null)]
    public async Task Editar_conserva_cambia_o_vacia_la_direccion_guardada(bool cambiar, string? enviada, string? guardada)
    {
        var proveedor = new ProveedorPlataformaCae("portal", "Portal");
        var proveedores = new ProveedoresPlataformaCaeQueryContextFalso();
        proveedores.ListaProveedores.Add(proveedor);
        var canal = CanalGestionDocumental.DePlataforma(Guid.NewGuid(), "Acceso", proveedor.Id, ConCredenciales, null, null);
        var handler = new EditarCanalGestionCommandHandler(
            new UnCanal(canal), new AlcanceDatosServiceFalso(tieneAccesoTotal: true), proveedores,
            new CaeManager.Application.Documentos.Acreditacion.AcreditacionesDelCanalService(new CaeManager.Application.Tests.Documentos.DocumentosQueryContextFalso(), new CaeManager.Application.Tests.Documentos.AcreditacionDocumentoPlataformaRepositorioFalso()), new UnitOfWorkFalso());

        var resultado = await handler.Handle(
            new EditarCanalGestionCommand(canal.Id, "Otro nombre", proveedor.Id, enviada, null, null, "Nota",
                Version: canal.Version, CambiarUrlAcceso: cambiar),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        canal.EtiquetaProposito.Should().Be("Otro nombre");
        canal.UrlAcceso.Should().Be(guardada);
    }

    private sealed class UnCanal(CanalGestionDocumental canal) : ICanalGestionDocumentalRepository
    {
        public Task<CanalGestionDocumental?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(canal.Id == id ? canal : null);

        public Task<IReadOnlyList<CanalGestionDocumental>> ObtenerPorCentroAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Agregar(CanalGestionDocumental nuevo) => throw new NotSupportedException();
    }
}
