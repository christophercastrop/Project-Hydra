using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// DI-4, opción A (decisión del 2026-11-24): la salida con el token caducado (la fecha máxima del Centro vencida) se registra si
/// hay una entrada abierta de esa misma credencial en ese mismo Centro. Solo la salida: la entrada con el token caducado, la
/// salida sin esa entrada abierta y la firma alterada, el <c>kid</c> desconocido, otro Centro u otro Tenant TCE siguen
/// respondiendo «credencial no válida», sin fila. La comprobación, en cambio, dice «carné caducado» si lo único que falla es la
/// fecha (decisión del 2026-12-24). La credencial revocada, en estado Caducada o de serie antigua sobre la entrada
/// abierta (decisión del 2026-11-25) está en ComprobarCredencialTests.SalidaSiempre.cs.
/// </summary>
public partial class ComprobarCredencialTests
{
    // El día de negocio de los tests es el de Ahora (17/11/2026); la fecha máxima caducada, la víspera.
    private static readonly DateOnly Hoy = DateOnly.FromDateTime(Ahora.UtcDateTime);
    private static readonly DateOnly Ayer = Hoy.AddDays(-1);

    private void EnRegla()
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
    }

    [Theory]
    [InlineData("portería")]
    [InlineData("Gestor CAE")]
    public async Task La_salida_con_el_token_caducado_y_la_entrada_abierta_de_esa_credencial_se_registra(string quien)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var clave = Guid.NewGuid();
        var comando = new RegistrarSalidaCommand(Token(fechaMaxima: Ayer), _centro, clave, EntradaAbierta());

        var resultado = quien == "portería"
            ? await Registrar(comando, null, null, null)
            : await Registrar(comando, ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound), Guid.NewGuid(), null);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Tipo.Should().Be(TipoRegistroAcceso.Salida);
        resultado.Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado,
            "con el token caducado la comprobación diría «no válida»: no podría entrar");
        var salida = _registros.Filas[^1];
        (salida.CentroId, salida.ContratoAccesoId, salida.EmpresaContratistaId).Should().Be((_centro, _contrato.Id, _contrato.EmpresaContratistaId));
        (salida.CredencialId, salida.TenantOrigenId, salida.TrabajadorOrigenId).Should().Be((_credencial.Id, _tenantContratista, _trabajador));
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);

        // Repetir la clave devuelve la misma fila, sin otra.
        var repetido = await Registrar(comando, quien == "portería" ? null : ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound),
            quien == "portería" ? null : salida.RegistradoPorUsuarioId, null);
        (repetido.Valor.RegistroId, repetido.Valor.YaRegistrado).Should().Be((salida.Id, true));
        _registros.Filas.Should().HaveCount(2);
    }

    // Hueco declarado en las PR de O0-3 y O0-3b, no regla de producto: la relajación no mira el medio, así que una salida que
    // llega al servidor como «sin conexión» con el token caducado también se registra (y con la credencial revocada, Caducada
    // o de serie antigua: ComprobarCredencialTests.SalidaSiempre.cs). D-29 y el cierre de AF-12 hablan de lo que decide
    // el dispositivo sin conexión, que todavía no existe; si AF-12 fija otra cosa para la salida, este test lo hará visible.
    [Fact]
    public async Task Hoy_la_salida_sin_conexion_con_el_token_caducado_tambien_se_registra()
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();

        var resultado = await Registrar(new RegistrarSalidaCommand(
            Token(fechaMaxima: Ayer), _centro, Guid.NewGuid(), EntradaAbierta(), MedioRegistroAcceso.SinConexion, Ahora.UtcDateTime.AddHours(-1)), null, null, null);

        resultado.EsExitoso.Should().BeTrue();
        _registros.Filas[^1].Medio.Should().Be(MedioRegistroAcceso.SinConexion);
    }

    [Fact]
    public async Task La_fecha_maxima_de_hoy_aun_vale_y_la_salida_lleva_el_veredicto_evaluado()
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();

        (await Salir(Token(fechaMaxima: Hoy))).Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.Autorizado,
            "el último día de la fecha máxima el token no ha caducado");
    }

    [Fact]
    public async Task La_salida_con_el_token_caducado_sin_entrada_abierta_se_rechaza_como_credencial_no_valida()
    {
        EnRegla();

        (await Salir(Token(fechaMaxima: Ayer))).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida,
            "«sin entrada abierta» diría que el token caducado es de una credencial vigente");
        _registros.Filas.Should().BeEmpty();

        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        (await Salir(Token(fechaMaxima: Ayer))).EsExitoso.Should().BeTrue();
        (await Salir(Token(fechaMaxima: Ayer))).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida, "la entrada ya se cerró");
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
    }

    [Fact]
    public async Task La_entrada_con_el_token_caducado_se_sigue_rechazando()
    {
        EnRegla();

        (await Entrar(Token(fechaMaxima: Ayer))).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);

        // Tampoco con una entrada ya abierta (otra entrada sobre ella) ni aunque todo esté en regla.
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        (await Entrar(Token(fechaMaxima: Ayer))).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada);
    }

    [Fact]
    public async Task La_salida_con_el_token_caducado_y_la_entrada_abierta_en_otro_Centro_se_rechaza()
    {
        EnRegla();
        var otroCentro = Guid.NewGuid();
        _registros.Filas.Add(EntradaYaRegistrada(otroCentro, _credencial.Id));

        // El token cubre los dos Centros, caducado; la entrada abierta es del otro.
        var token = _firmante.Firmar(new CredencialParaFirmar(_credencial.Id, _credencial.Serie,
            [new CentroConFechaMaxima(_centro, Ayer), new CentroConFechaMaxima(otroCentro, Ayer)])).Single();
        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);

        // Con la entrada abierta aquí, un token caducado que no cubre este Centro tampoco vale.
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        (await Salir(Token(centro: otroCentro, fechaMaxima: Ayer))).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);

        _registros.Filas.Select(f => (f.CentroId, f.Tipo)).Should().Equal(
            (otroCentro, TipoRegistroAcceso.Entrada), (_centro, TipoRegistroAcceso.Entrada));
    }

    [Fact]
    public async Task La_salida_con_el_token_caducado_y_la_entrada_abierta_de_otra_credencial_del_Trabajador_se_rechaza()
    {
        EnRegla();
        _registros.Filas.Add(EntradaYaRegistrada(_centro, Guid.NewGuid()));

        (await Salir(Token(fechaMaxima: Ayer))).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida,
            "DI-4 pide la entrada abierta de esa misma credencial");
        _registros.Filas.Should().ContainSingle();

        // Con el token vigente, la salida sobre la entrada de otra credencial sigue admitiéndose (credencial reemitida).
        (await Salir(Token())).EsExitoso.Should().BeTrue();
    }

    // Lo que nunca se admite, tampoco sobre la entrada abierta de esa credencial (decisión del 2026-11-25).
    [Theory]
    [InlineData("firma alterada")]
    [InlineData("kid desconocido")]
    [InlineData("de otro Tenant TCE")]
    public async Task La_salida_con_el_token_caducado_y_la_firma_alterada_un_kid_desconocido_u_otro_Tenant_TCE_se_rechaza(string caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token(fechaMaxima: Ayer);
        switch (caso)
        {
            case "firma alterada": token = token[..^1] + (token[^1] == 'A' ? 'B' : 'A'); break;
            case "kid desconocido": token = token.Replace("v1.k1.", "v1.k9.", StringComparison.Ordinal); break;
            case "de otro Tenant TCE": _credenciales.Filas.Clear(); break; // la RLS y el filtro de Tenant no la devuelven
        }

        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada);
    }

    [Theory]
    [InlineData(CapacidadPrivilegio.Impersonacion)]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento)]
    [InlineData(CapacidadPrivilegio.BreakGlass)]
    public async Task Bajo_una_sesion_privilegiada_la_salida_con_el_token_caducado_no_llega_al_handler(CapacidadPrivilegio capacidad)
    {
        // RegistrosAcceso no guarda actor real ni usuario simulado: ninguna sesión privilegiada registra en la portería, tampoco
        // la salida relajada. El behavior la corta antes del handler, con la entrada abierta y el usuario simulado = la portería.
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var sesion = new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), capacidad, _portero);
        var behavior = new AutorizacionEscrituraBehavior<RegistrarSalidaCommand, Result<RegistroAccesoDto>>(
            new UsuarioActual(_portero), new ConSesionPrivilegiadaFalsa(sesion), new SinTenantFalso());
        var handlerAlcanzado = false;

        var resultado = await behavior.Handle(new RegistrarSalidaCommand(Token(fechaMaxima: Ayer), _centro, Guid.NewGuid(), EntradaAbierta()),
            _ =>
            {
                handlerAlcanzado = true;
                return Task.FromResult(Result.Exito(new RegistroAccesoDto(Guid.Empty, TipoRegistroAcceso.Salida,
                    VeredictoRegistroAcceso.NoAutorizado, Ahora.UtcDateTime, false)));
            }, CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        handlerAlcanzado.Should().BeFalse();
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada);
    }

    // ---------------------------------------------------------------- Comprobar: «Carné caducado» (decisión del 2026-12-24)

    [Theory]
    [InlineData("portería", "ninguna")]
    [InlineData("Gestor CAE", "ninguna")]
    [InlineData("portería", "ya cerrada")]
    [InlineData("portería", "de otra credencial")]
    public async Task Un_carne_autentico_al_que_solo_le_falla_la_fecha_se_dice_caducado_sin_ningun_dato(string quien, string entrada)
    {
        EnRegla();
        if (entrada == "ya cerrada")
        {
            (await Entrar(Token())).EsExitoso.Should().BeTrue();
            (await Salir(Token())).EsExitoso.Should().BeTrue();
        }
        if (entrada == "de otra credencial")
            _registros.Filas.Add(EntradaYaRegistrada(_centro, Guid.NewGuid()));

        var dto = await ComprobarOk(Token(fechaMaxima: Ayer), quien == "portería"
            ? null : ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound));

        dto.Should().BeSameAs(ComprobacionCredencialDto.Caducado);
        dto.Should().BeEquivalentTo(ComprobacionCredencialDto.NoValida with { Resultado = ResultadoComprobacionCredencial.CarneCaducado },
            "aparte del resultado no lleva nada: ni nombre, ni documento, ni la fecha");
        _trazas.Filas.Should().ContainSingle().Which.DatosDespues.Should().Be("{\"Resultado\":\"CarneCaducado\"}");
    }

    // Con la fecha vencida y algo más que falle, la respuesta y la traza son las mismas que con la fecha en regla.
    [Theory]
    [InlineData("firma alterada")]
    [InlineData("kid desconocido")]
    [InlineData("de otro Tenant TCE")]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    [InlineData("otro Centro")]
    public async Task Un_token_caducado_al_que_ademas_le_falla_otra_cosa_no_se_distingue_de_una_credencial_no_valida(string caso)
    {
        EnRegla();
        var token = Token(fechaMaxima: Ayer);
        switch (caso)
        {
            case "firma alterada": token = token[..^1] + (token[^1] == 'A' ? 'B' : 'A'); break;
            case "kid desconocido": token = token.Replace("v1.k1.", "v1.k9.", StringComparison.Ordinal); break;
            case "de otro Tenant TCE": _credenciales.Filas.Clear(); break; // la RLS y el filtro de Tenant no la devuelven
            case "otro Centro": token = Token(centro: Guid.NewGuid(), fechaMaxima: Ayer); break;
            default: Invalidar(caso); break;
        }

        (await ComprobarOk(token)).Should().BeSameAs(ComprobacionCredencialDto.NoValida);
        _trazas.Filas.Should().ContainSingle().Which.DatosDespues.Should().Be("{\"Resultado\":\"CredencialNoValida\"}");
    }

    [Fact]
    public async Task Sin_el_Centro_asignado_un_carne_caducado_se_deniega_sin_decirlo_ni_dejar_traza()
    {
        EnRegla();
        var otroCentro = Guid.NewGuid();

        (await Comprobar(Token(centro: otroCentro, fechaMaxima: Ayer), centro: otroCentro)).Error
            .Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _trazas.Filas.Should().BeEmpty();
    }

    [Fact]
    public void Cubre_solo_mira_el_Centro_y_Admite_sigue_exigiendo_la_serie_vigente_y_la_fecha()
    {
        var centro = Guid.NewGuid();
        var otro = Guid.NewGuid();
        static CentroConFechaMaxima C(Guid id, DateOnly fecha) => new(id, fecha);
        static CredencialVerificada Con(int serie, params CentroConFechaMaxima[] centros) => new("k1", Guid.NewGuid(), serie, centros);

        Con(1, C(centro, Ayer)).Cubre(centro).Should().BeTrue("con la fecha vencida");
        Con(1, C(centro, Hoy)).Cubre(centro).Should().BeTrue("con la fecha vigente");
        Con(1, C(otro, Ayer), C(otro, Hoy)).Cubre(centro).Should().BeFalse("el token no cubre el Centro");
        Con(1, C(centro, Ayer), C(otro, Hoy)).Cubre(centro).Should().BeTrue();
        Con(1, C(centro, Ayer)).Admite(centro, Hoy, 1).Should().BeFalse("Admite no cambia: la entrada sigue rechazando la fecha vencida");
        Con(1, C(centro, Hoy)).Admite(centro, Hoy, 2).Should().BeFalse("ni la serie antigua");
        Con(1, C(centro, Hoy)).Admite(centro, Hoy, 1).Should().BeTrue("hoy es el último día de la fecha máxima");
    }

    private RegistroAcceso EntradaYaRegistrada(Guid centro, Guid credencialId) =>
        RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.LugarRegistroAcceso(centro, _contrato.Id, _contrato.EmpresaContratistaId),
            new RegistroAcceso.Sujeto(credencialId, _tenantContratista, _trabajador, "Pilar Sanjuán Aznar"),
            VeredictoRegistroAcceso.Autorizado, Ahora.UtcDateTime.AddHours(-2), Ahora.UtcDateTime.AddHours(-1), _portero, null,
            Guid.NewGuid());

    private sealed class ConSesionPrivilegiadaFalsa(SesionPrivilegiadaActiva sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(sesion);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(sesion);
    }
}
