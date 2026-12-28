using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Decisión del 2026-11-25 (sigue a D-4 y DI-4): un Trabajador con una entrada abierta siempre puede salir. Con la entrada
/// abierta de esa misma credencial en ese mismo Centro, la salida se registra aunque la credencial esté revocada, en estado
/// Caducada o el token sea de una serie antigua (sin reemisión), y la fila queda No autorizado. La comprobación lo dice con
/// <see cref="ComprobacionCredencialDto.SoloSalida"/> para que la portería ofrezca «Registrar salida». Sin esa entrada todo
/// sigue igual: «credencial no válida», sin fila y sin ningún dato. La firma alterada, el <c>kid</c> desconocido y otro Tenant
/// TCE no se admiten nunca (ComprobarCredencialTests.SalidaTokenCaducado.cs).
/// </summary>
public partial class ComprobarCredencialTests
{
    // Serie antigua: el token se firmó antes de regenerar la credencial (mismo Id, serie siguiente) y no se reemitió.
    private void Invalidar(string caso)
    {
        switch (caso)
        {
            case "revocada": _credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, Guid.NewGuid(), Ahora.UtcDateTime); break;
            case "caducada": _credencial.Caducar(Ahora.UtcDateTime); break;
            case "serie antigua": _credencial.Regenerar("Pilar Sanjuán Aznar", "12345678Z", Guid.NewGuid(), Ahora.UtcDateTime); break;
            default: throw new ArgumentOutOfRangeException(nameof(caso));
        }
    }

    // ---------------------------------------------------------------- Registrar la salida

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Con_la_entrada_abierta_de_esa_credencial_la_salida_se_registra_como_no_autorizado(string caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token();
        Invalidar(caso);
        var clave = Guid.NewGuid();

        var resultado = await Salir(token, clave);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Tipo.Should().Be(TipoRegistroAcceso.Salida);
        resultado.Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado, "la credencial no vale para entrar");
        var salida = _registros.Filas[^1];
        (salida.CentroId, salida.CredencialId, salida.TrabajadorOrigenId).Should().Be((_centro, _credencial.Id, _trabajador));
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);

        // El reintento con la misma clave devuelve la misma fila; otra salida ya no tiene entrada abierta.
        (await Salir(token, clave)).Valor.YaRegistrado.Should().BeTrue();
        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida, "la entrada ya se cerró");
        _registros.Filas.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Tambien_con_el_token_caducado_ademas(string caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token(fechaMaxima: Ayer);
        Invalidar(caso);

        (await Salir(token)).Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
    }

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Sin_entrada_abierta_la_salida_se_rechaza_como_credencial_no_valida(string caso)
    {
        EnRegla();
        var token = Token();
        Invalidar(caso);

        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida,
            "«sin entrada abierta» diría que es una credencial vigente");
        _registros.Filas.Should().BeEmpty();
    }

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Con_la_entrada_abierta_de_otra_credencial_del_Trabajador_la_salida_se_rechaza(string caso)
    {
        EnRegla();
        _registros.Filas.Add(EntradaYaRegistrada(_centro, Guid.NewGuid()));
        var token = Token();
        Invalidar(caso);

        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida, "la entrada abierta tiene que ser de esa credencial");
        _registros.Filas.Should().ContainSingle();
    }

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Con_la_entrada_abierta_en_otro_Centro_o_un_token_que_no_cubre_el_Centro_la_salida_se_rechaza(string caso)
    {
        EnRegla();
        var otroCentro = Guid.NewGuid();
        _registros.Filas.Add(EntradaYaRegistrada(otroCentro, _credencial.Id));
        // El token cubre los dos Centros; la entrada abierta es del otro.
        var deLosDos = _firmante.Firmar(new CredencialParaFirmar(_credencial.Id, _credencial.Serie,
            [new CentroConFechaMaxima(_centro, FechaMaxima), new CentroConFechaMaxima(otroCentro, FechaMaxima)])).Single();
        var delOtro = Token(centro: otroCentro);
        Invalidar(caso);

        (await Salir(deLosDos)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida, "la entrada abierta es de otro Centro");

        // Con la entrada abierta aquí, un token que no cubre este Centro tampoco vale.
        _registros.Filas.Add(EntradaYaRegistrada(_centro, _credencial.Id));
        (await Salir(delOtro)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida, "el token no cubre este Centro");
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Entrada);
    }

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task La_entrada_con_esa_credencial_se_sigue_rechazando_aunque_haya_una_entrada_abierta(string caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token();
        Invalidar(caso);

        (await Entrar(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada);
    }

    [Theory]
    [InlineData(false, "vigente")]
    [InlineData(true, "vigente")]
    [InlineData(false, "sin asignación")]
    [InlineData(true, "durante el registro")]
    [InlineData(true, "sin aceptadas")]
    [InlineData(true, "sin asignación")]
    [InlineData(true, "centro de baja")]
    public async Task La_credencial_reemitida_solo_cierra_la_entrada_de_la_anterior_si_acredita_la_identidad(bool corregida, string caso)
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var aptitud = Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var entrada = _registros.Filas.Single();
        entrada.ParticipacionContratoAccesoId.Should().NotBeNull();
        _credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _portero, Ahora.UtcDateTime);
        var reemitida = CredencialAcceso.Emitir(
            new(_tenantContratista, _trabajador, _credencial.SujetoNombre, _credencial.SujetoDocumentoIdentidad),
            _portero, Ahora.UtcDateTime, _credencial.Serie);
        _credenciales.Filas.Add(reemitida);
        var token = _firmante.Firmar(new CredencialParaFirmar(reemitida.Id, reemitida.Serie,
            [new CentroConFechaMaxima(_centro, FechaMaxima)])).Single();
        if (caso == "sin asignación")
            _contratos.AsignacionesIndividuales.Clear();
        if (corregida)
        {
            void Corregir() => _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X";
            if (caso == "durante el registro")
                _registros.AlCotejarSalida = Corregir;
            else
                Corregir();
            if (caso == "sin aceptadas")
                foreach (var evidencia in _evidencias)
                    evidencia.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Datos incorrectos", _portero, Ahora.UtcDateTime);
            if (caso == "centro de baja")
            {
                _asignaciones.CentroEliminado = _centro;
                _asignaciones.ConEntradasAbiertas = true;
                (await Comprobar(token)).EsExitoso.Should().BeFalse();
            }

            (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
            _registros.Filas.Should().ContainSingle();
            (await Salir(Token())).EsExitoso.Should().BeTrue();
            return;
        }

        aptitud.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "El nombre no coincide", _portero, Ahora.UtcDateTime);

        var resultado = await Salir(token);

        resultado.Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
        var salida = _registros.Filas[^1];
        salida.CredencialId.Should().Be(reemitida.Id);
        salida.ContratoAccesoId.Should().Be(entrada.ContratoAccesoId);
        salida.ParticipacionContratoAccesoId.Should().Be(entrada.ParticipacionContratoAccesoId);
        salida.VeredictoAlRegistrar.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
    }

    // ---------------------------------------------------------------- Comprobar: la portería ofrece la salida

    [Theory]
    [InlineData("revocada", "portería")]
    [InlineData("caducada", "portería")]
    [InlineData("serie antigua", "portería")]
    [InlineData("revocada", "Gestor CAE")]
    public async Task Con_la_entrada_abierta_de_esa_credencial_la_comprobacion_solo_ofrece_la_salida(string caso, string quien)
    {
        EnRegla();
        // El DNI parcial que la portería ve en la comprobación normal del mismo Trabajador, con la credencial aún válida.
        var dniParcialNormal = (await ComprobarOk(Token())).DocumentoIdentidad;
        _trazas.Filas.Clear();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token();
        Invalidar(caso);

        var dto = await ComprobarOk(token, quien == "portería" ? null : ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound));

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.CredencialNoValida, "no puede entrar");
        dto.SoloSalida.Should().BeTrue();
        dto.Nombre.Should().Be(_credencial.SujetoNombre, "la portería tiene que saber de quién registra la salida");
        // Decisión del 2026-12-05, (a): el DNI parcial, para comprobar que quien sale es el titular de la entrada que se cierra.
        // El mismo que en la comprobación normal de portería, y parcial también para el Gestor CAE.
        dniParcialNormal.Should().Be("****678Z");
        dto.DocumentoIdentidad.Should().Be(dniParcialNormal);
        (dto.EmpresaContratistaId, dto.EmpresaContratista, dto.FechaMaxima, dto.TrabajadorId, dto.ContratoAccesoId)
            .Should().Be(((Guid?)null, (string?)null, (DateOnly?)null, (Guid?)null, (Guid?)null), "ningún otro dato");
        dto.RequisitosPendientes.Should().BeEmpty();
        _registros.Filas.Should().ContainSingle("comprobar no escribe nada en la bitácora");
        // Su fila de auditoría (O0-1) dice «credencial no válida» con la marca de solo salida, que la separa de una comprobación
        // que no mostró nada (esta mostró el nombre y el DNI parcial), y nada del Trabajador: ni el nombre ni el documento.
        var traza = _trazas.Filas.Should().ContainSingle().Subject;
        traza.DatosDespues.Should().Be("{\"Resultado\":\"CredencialNoValida\",\"SoloSalida\":true}");
        SinDatosDelTrabajador(traza, token);
    }

    // ---------------------------------------------------------------- Convive con la rotación de emergencia (O0-2, #137)

    // La emergencia retira todas las claves al momento: ningún token emitido antes verifica, y esta salida no lo reabre. El
    // firmante falso lo simula vaciando lo firmado; que el llavero real deje de verificar, también la clave que la rotación
    // ordinaria conservaba 30 días para las salidas, lo fija FirmanteCredencialAccesoTests (IntegrationTests).
    [Theory]
    [InlineData(null)]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Tras_la_rotacion_de_emergencia_ni_la_comprobacion_ni_la_salida_admiten_el_token_aunque_haya_entrada_abierta(string? caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token(fechaMaxima: Ayer);
        if (caso is not null) Invalidar(caso);
        (await ComprobarOk(token)).SoloSalida.Should().BeTrue("antes de la emergencia la portería ofrecía la salida");

        _firmante.RetirarTodo();

        (await ComprobarOk(token)).Should().BeSameAs(ComprobacionCredencialDto.NoValida);
        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada);
    }

    // ---------------------------------------------------------------- Comprobar: los demás rechazos

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Con_la_entrada_ya_cerrada_la_comprobacion_no_ofrece_la_salida(string caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        (await Salir(Token())).EsExitoso.Should().BeTrue();
        var token = Token();
        Invalidar(caso);

        (await ComprobarOk(token)).Should().BeSameAs(ComprobacionCredencialDto.NoValida, "su última fila en el Centro es una salida");
        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
    }

    [Fact]
    public async Task Sin_capacidad_o_fuera_del_Centro_asignado_no_se_ofrece_la_salida_aunque_haya_entrada_abierta()
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token();
        Invalidar("revocada");
        var verificaciones = _firmante.Verificaciones;

        (await Comprobar(token, ConPuerta())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Comprobar(token, centro: Guid.NewGuid())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);

        _firmante.Verificaciones.Should().Be(verificaciones, "la denegación llega antes de mirar el token");
        _trazas.Filas.Should().BeEmpty("la denegación no escribe nada");
    }

    // El token caducado solo (credencial Emitida y de serie vigente) también tiene que llegar a «Registrar salida»: sin esto la
    // portería no ofrecería la salida que el comando sí admite (DI-4).
    [Theory]
    [InlineData(null)]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Con_el_token_caducado_y_la_entrada_abierta_de_esa_credencial_la_comprobacion_tambien_solo_ofrece_la_salida(string? caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token(fechaMaxima: Ayer);
        if (caso is not null) Invalidar(caso);

        var dto = await ComprobarOk(token);

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.CredencialNoValida, "no puede entrar");
        dto.SoloSalida.Should().BeTrue();
        dto.Nombre.Should().Be(_credencial.SujetoNombre);
        dto.DocumentoIdentidad.Should().Be("****678Z", "el DNI parcial, como en la comprobación normal de portería");
        (dto.FechaMaxima, dto.TrabajadorId).Should().Be(((DateOnly?)null, (Guid?)null), "ningún otro dato");

        (await Salir(token)).Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado, "lo que la comprobación ofrece, el comando lo admite");
    }

    // Hueco declarado en la PR, no regla de producto: la relajación no mira el medio (como en SalidaTokenCaducado.cs).
    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Hoy_la_salida_sin_conexion_con_la_credencial_que_ya_no_vale_tambien_se_registra(string caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token();
        Invalidar(caso);

        var resultado = await Registrar(new RegistrarSalidaCommand(
            token, _centro, Guid.NewGuid(), EntradaAbierta(), MedioRegistroAcceso.SinConexion, Ahora.UtcDateTime.AddHours(-1)), null, null, null);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
    }

    /// <summary>
    /// Con varios puestos, la salida cierra la entrada que se comprobó. Si otro puesto registró esa salida y una entrada nueva, la
    /// nueva sigue abierta hasta comprobarla. Vale también con la credencial que solo permite salir.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task La_salida_cierra_la_entrada_comprobada_y_no_una_posterior(string? caso)
    {
        EnRegla();
        var token = Token();
        var primera = (await Entrar(token)).Valor.RegistroId;
        var comprobada = (await ComprobarOk(token)).EntradaAbiertaId;
        comprobada.Should().Be(primera);
        (await Salir(token)).EsExitoso.Should().BeTrue();
        var segunda = (await Entrar(token)).Valor.RegistroId;
        if (caso is not null) Invalidar(caso);

        (await Salir(token, entrada: comprobada)).Error.Should().Be(RegistroAccesoErrores.EntradaDistinta);

        _registros.Filas.Should().HaveCount(3, "no se escribe nada");
        var actual = await ComprobarOk(token);
        (actual.SoloSalida, actual.EntradaAbiertaId).Should().Be((caso is not null, segunda));
        (await Salir(token, entrada: actual.EntradaAbiertaId)).EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// La clave confirma la salida que ya registró, y solo esa: con otra entrada es otro evento. El reintento de la primera
    /// sigue valiendo aunque el Trabajador haya vuelto a entrar, también con la misma hora del servidor en todos los movimientos.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("revocada")]
    public async Task La_clave_de_una_salida_no_confirma_la_de_otra_entrada(string? caso)
    {
        EnRegla();
        var token = Token();
        var clave = Guid.NewGuid();
        var primera = (await Entrar(token)).Valor.RegistroId;
        var salida = (await Salir(token, clave, entrada: primera)).Valor;
        var segunda = (await Entrar(token)).Valor.RegistroId;
        if (caso is not null) Invalidar(caso);

        (await Salir(token, clave, entrada: segunda)).Error.Should().Be(RegistroAccesoErrores.ClaveYaUsada);

        (await Salir(token, clave, entrada: primera)).Valor.Should().Be(salida with { YaRegistrado = true });
        _registros.Filas.Should().HaveCount(3, "no se escribe nada");
        (await ComprobarOk(token)).EntradaAbiertaId.Should().Be(segunda, "la entrada nueva sigue abierta");
    }

    [Theory]
    [InlineData(false, "RegistroAcceso.SinEntradaAbierta")]
    [InlineData(true, "RegistroAcceso.CredencialNoValida")]
    public async Task Sin_entrada_que_cerrar_la_respuesta_no_cambia_aunque_se_diga_una(bool revocada, string error)
    {
        EnRegla();
        var token = Token();
        var entrada = (await Entrar(token)).Valor.RegistroId;
        (await Salir(token)).EsExitoso.Should().BeTrue();
        if (revocada) Invalidar("revocada");

        (await Salir(token, entrada: entrada)).Error.Codigo.Should().Be(error);
        _registros.Filas.Should().HaveCount(2);
    }

    [Fact]
    public async Task La_salida_con_hora_anterior_a_la_entrada_se_registra_a_la_hora_de_esta_con_la_marca_tambien_al_repetir()
    {
        EnRegla();
        var entrada = await Entrar(Token());
        entrada.EsExitoso.Should().BeTrue();
        var comando = new RegistrarSalidaCommand(Token(), _centro, Guid.NewGuid(), EntradaAbierta());
        // El reloj del servidor retrocede un minuto entre la entrada y la salida.
        var antes = Ahora.AddMinutes(-1);

        var salida = await Registrar(comando, null, null, null, antes);
        var repetida = await Registrar(comando, null, null, null, antes);

        salida.EsExitoso.Should().BeTrue();
        (salida.Valor.HoraCorregida, salida.Valor.OcurridoEnUtc).Should().Be((true, entrada.Valor.OcurridoEnUtc));
        repetida.Valor.YaRegistrado.Should().BeTrue();
        repetida.Valor.HoraCorregida.Should().BeTrue("la repetición relee la fila y devuelve su marca");
    }

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Sin_entrada_abierta_la_comprobacion_sigue_sin_ningun_dato(string caso)
    {
        EnRegla();
        var token = Token();
        Invalidar(caso);

        (await ComprobarOk(token)).Should().BeSameAs(ComprobacionCredencialDto.NoValida);
        // Sin la marca de solo salida: esta comprobación no mostró nada.
        _trazas.Filas.Should().ContainSingle().Which.DatosDespues.Should().Be("{\"Resultado\":\"CredencialNoValida\"}");
    }

    [Theory]
    [InlineData("revocada")]
    [InlineData("caducada")]
    [InlineData("serie antigua")]
    public async Task Con_la_entrada_abierta_de_otra_credencial_o_en_otro_Centro_la_comprobacion_sigue_sin_ningun_dato(string caso)
    {
        EnRegla();
        var otroCentro = Guid.NewGuid();
        _registros.Filas.Add(EntradaYaRegistrada(_centro, Guid.NewGuid()));
        _registros.Filas.Add(EntradaYaRegistrada(otroCentro, _credencial.Id));
        var token = Token();
        var delOtro = Token(centro: otroCentro);
        Invalidar(caso);

        (await ComprobarOk(token)).Should().BeSameAs(ComprobacionCredencialDto.NoValida, "la entrada abierta aquí es de otra credencial");
        (await ComprobarOk(delOtro)).Should().BeSameAs(ComprobacionCredencialDto.NoValida,
            "el token no cubre este Centro, y la entrada de esa credencial es del otro");
    }

    [Theory]
    [InlineData("firma alterada")]
    [InlineData("kid desconocido")]
    [InlineData("de otro Tenant TCE")]
    public async Task Lo_que_nunca_se_admite_tampoco_ofrece_la_salida(string caso)
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();
        var token = Token();
        switch (caso)
        {
            case "firma alterada": token = token[..^1] + (token[^1] == 'A' ? 'B' : 'A'); break;
            case "kid desconocido": token = token.Replace("v1.k1.", "v1.k9.", StringComparison.Ordinal); break;
            case "de otro Tenant TCE": _credenciales.Filas.Clear(); break; // la RLS y el filtro de Tenant no la devuelven
        }

        (await ComprobarOk(token)).Should().BeSameAs(ComprobacionCredencialDto.NoValida);
        (await Salir(token)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
        // Con la entrada abierta, la fila de la comprobación tampoco lleva la marca de solo salida.
        _trazas.Filas.Should().ContainSingle().Which.DatosDespues.Should().Be("{\"Resultado\":\"CredencialNoValida\"}");
    }

    [Fact]
    public async Task Con_la_credencial_en_regla_la_comprobacion_no_marca_solo_salida()
    {
        EnRegla();
        (await Entrar(Token())).EsExitoso.Should().BeTrue();

        var dto = await ComprobarOk(Token());

        dto.Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado);
        dto.SoloSalida.Should().BeFalse();
        dto.DentroDesdeUtc.Should().Be(_registros.Filas.Single().OcurridoEnUtc);
    }

    // ---------------------------------------------------------------- Comprobar: desde cuándo está dentro (decisión del 2026-12-24)

    // La hora sale solo si esta credencial puede cerrar esa entrada, con la misma regla que el registro de la salida; el veredicto
    // no la cambia. «Solo salida» y «credencial no válida» no la llevan.
    [Theory]
    [InlineData("autorizado", "suya", ResultadoComprobacionCredencial.Autorizado, true)]
    [InlineData("autorizado", "de otra credencial de la misma persona", ResultadoComprobacionCredencial.Autorizado, true)]
    [InlineData("autorizado", "ninguna", ResultadoComprobacionCredencial.Autorizado, false)]
    [InlineData("autorizado", "ya cerrada", ResultadoComprobacionCredencial.Autorizado, false)]
    [InlineData("autorizado", "en otro Centro", ResultadoComprobacionCredencial.Autorizado, false)]
    [InlineData("autorizado", "de otra credencial con otra identidad", ResultadoComprobacionCredencial.Autorizado, false)]
    [InlineData("requisito pendiente", "suya", ResultadoComprobacionCredencial.NoAutorizado, true)]
    [InlineData("requisito pendiente", "ninguna", ResultadoComprobacionCredencial.NoAutorizado, false)]
    [InlineData("sin asignación", "suya", ResultadoComprobacionCredencial.NoAutorizado, true)]
    [InlineData("sin asignación", "ninguna", ResultadoComprobacionCredencial.NoAutorizado, false)]
    [InlineData("requiere reemisión", "suya", ResultadoComprobacionCredencial.NoAutorizado, true)]
    [InlineData("requiere reemisión", "de otra credencial de la misma persona", ResultadoComprobacionCredencial.NoAutorizado, false)]
    [InlineData("requiere reemisión", "ninguna", ResultadoComprobacionCredencial.NoAutorizado, false)]
    [InlineData("revocada", "suya", ResultadoComprobacionCredencial.CredencialNoValida, false)]
    [InlineData("revocada", "ninguna", ResultadoComprobacionCredencial.CredencialNoValida, false)]
    public async Task La_comprobacion_dice_desde_cuando_esta_dentro_solo_si_esta_credencial_puede_cerrar_la_entrada(
        string situacion, string entrada, ResultadoComprobacionCredencial resultado, bool conHora)
    {
        Dar(_formacion, new DateOnly(2026, 6, 1));
        var aptitud = Dar(_aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var token = Token();
        var abierta = EntradaYaRegistrada(
            entrada == "en otro Centro" ? Guid.NewGuid() : _centro,
            entrada.StartsWith("de otra credencial", StringComparison.Ordinal) ? Guid.NewGuid() : _credencial.Id);
        if (entrada != "ninguna")
            _registros.Filas.Add(abierta);
        if (entrada == "ya cerrada")
            (await Salir(token)).EsExitoso.Should().BeTrue();
        _registros.CoincideDocumento = _ => entrada == "de otra credencial de la misma persona";
        switch (situacion)
        {
            case "autorizado": break;
            case "requisito pendiente":
                aptitud.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "El nombre no coincide", _portero, Ahora.UtcDateTime);
                break;
            case "sin asignación": _contratos.AsignacionesIndividuales.Clear(); break;
            case "requiere reemisión": _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X"; break;
            default: Invalidar(situacion); break;
        }
        var filas = _registros.Filas.Count;

        var porteria = await ComprobarOk(token);
        var completa = await ComprobarOk(token, ConPuerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound));

        foreach (var dto in new[] { porteria, completa })
        {
            dto.Resultado.Should().Be(resultado);
            dto.RequiereReemision.Should().Be(situacion == "requiere reemisión");
            dto.SoloSalida.Should().Be(situacion == "revocada" && entrada == "suya");
            dto.DentroDesdeUtc.Should().Be(conHora ? abierta.OcurridoEnUtc : null);
            dto.EntradaAbiertaId.Should().Be(conHora || dto.SoloSalida ? abierta.Id : null);
        }
        if (situacion == "revocada" && entrada == "ninguna")
            porteria.Should().BeSameAs(ComprobacionCredencialDto.NoValida);

        // Comprobar no escribe en la bitácora, y su fila de auditoría no lleva la hora ni dice que está dentro.
        _registros.Filas.Should().HaveCount(filas);
        var marca = situacion == "revocada" && entrada == "suya" ? ",\"SoloSalida\":true" : "";
        _trazas.Filas.Select(f => f.DatosDespues).Should().Equal(
            $"{{\"Resultado\":\"{resultado}\"{marca}}}", $"{{\"Resultado\":\"{resultado}\"{marca}}}");
    }

    [Fact]
    public async Task Con_dos_entradas_seguidas_la_hora_es_la_de_la_ultima_y_tras_la_salida_ya_no_hay_hora()
    {
        EnRegla();
        (await Entrar(Token(), horaDelServidor: Ahora.AddHours(-3))).EsExitoso.Should().BeTrue();
        (await Entrar(Token(), horaDelServidor: Ahora.AddHours(-1))).EsExitoso.Should().BeTrue();

        (await ComprobarOk(Token())).DentroDesdeUtc.Should().Be(Ahora.UtcDateTime.AddHours(-1));

        (await Salir(Token())).EsExitoso.Should().BeTrue();
        (await ComprobarOk(Token())).DentroDesdeUtc.Should().BeNull();
    }
}
