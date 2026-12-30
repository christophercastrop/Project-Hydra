using CaeManager.Application.Documentos;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Reclamaciones;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Reclamaciones;

/// <summary>
/// Z5-4 de la revisión de seguridad del 2026-10-23: el correo de la reclamación salía antes de guardar nada, así que
/// un fallo del guardado posterior (la base cae, el Gestor CAE cierra la pestaña) dejaba el correo entregado y sin
/// registro, y el reintento lo volvía a mandar a la Empresa contraparte.
///
/// <para>
/// Contrato: antes del primer correo queda guardado un registro previo del envío (<see cref="EnvioReclamacion"/>);
/// cada entrega se guarda en cuanto sale, sin el token de la pantalla; la reclamación se registra al final. Reintentar
/// la misma reclamación tras un fallo de guardado no vuelve a mandar el correo a quien ya consta que lo recibió, y un
/// fallo del correo nunca la deja registrada.
/// </para>
///
/// El doble <see cref="BaseFalsa"/> separa lo rastreado de lo guardado, como el contexto real: lo que un guardado
/// fallido no llegó a escribir desaparece al descartarse, y el reintento lee solo lo que quedó guardado.
/// </summary>
public class EnvioIdempotenteDeLaReclamacionTests
{
    private const string Contacto = "contacto@refrielectric.example";
    private const string Prl = "prl@refrielectric.example";

    private static readonly Guid TitularId = Guid.NewGuid();
    private static readonly Guid DocumentoId = Guid.NewGuid();

    private sealed class Entorno
    {
        public required RegistroEnvioReclamacionService Servicio { get; init; }
        public required BaseFalsa Base { get; init; }
        public required CorreoFalso Correo { get; init; }
        public required MediadorFalso Mediador { get; init; }
        public required List<string> Secuencia { get; init; }
        public required IntegracionesQueryContextFalso Integraciones { get; init; }
    }

    private static Entorno Construir(Guid? usuarioId = null, bool conBuzon = false)
    {
        var secuencia = new List<string>();
        var baseFalsa = new BaseFalsa(secuencia);
        var correo = new CorreoFalso(secuencia);
        var mediador = new MediadorFalso(secuencia);
        var integraciones = new IntegracionesQueryContextFalso();
        if (conBuzon)
            integraciones.ConexionesLista.Add(new ConexionIntegracion("buzon@tenant.example", "Buzón genérico del tenant"));

        var servicio = new RegistroEnvioReclamacionService(
            integraciones, correo, baseFalsa, new CurrentUserServiceFalso(usuarioId ?? UsuarioPorDefecto),
            new CorreoDelActorRealFalso(), mediador, NullLogger<RegistroEnvioReclamacionService>.Instance,
            baseFalsa, baseFalsa, baseFalsa,
            new(new Comunicaciones.RegistroExportacionFalso(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso()));

        return new Entorno { Servicio = servicio, Base = baseFalsa, Correo = correo, Mediador = mediador, Secuencia = secuencia, Integraciones = integraciones };
    }

    private static readonly Guid UsuarioPorDefecto = Guid.NewGuid();

    private static Task<Result> Enviar(Entorno entorno, string[] destinatarios, CancellationToken token = default, Guid? documentoId = null) =>
        entorno.Servicio.EnviarYRegistrarAsync(
            new TitularReclamacion(TitularId, "Refrielectric SL", AmbitoAplicacion.Empresa),
            [documentoId ?? DocumentoId],
            destinatarios,
            "Documentación pendiente",
            "<p>Nos faltan los EPI.</p>",
            token);

    [Fact]
    public async Task Solo_el_fallo_parcial_registrado_devuelve_las_direcciones_para_reintento()
    {
        var entorno = Construir();
        entorno.Correo.QueFallan.Add(Prl);

        var resultado = await Enviar(entorno, [Contacto, Prl]);

        var parcial = resultado.Should().BeOfType<EntregaParcialReclamacion>().Which;
        parcial.Entregados.Should().Equal(Contacto);
        parcial.Fallidos.Should().Equal(Prl);
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle().Which.DestinatarioEmail.Should().Be(Contacto);
    }

    // ---------------------------------------------------------------- orden

    [Fact]
    public async Task El_registro_previo_se_guarda_antes_del_primer_correo_y_la_reclamacion_despues_del_ultimo()
    {
        var entorno = Construir();

        var resultado = await Enviar(entorno, [Contacto, Prl]);

        resultado.EsExitoso.Should().BeTrue();
        entorno.Secuencia.Should().Equal(
            ["guardado(envio)", $"correo({Contacto})", "guardado(envio)", $"correo({Prl})", "guardado(envio)", "guardado(envio+reclamacion)"],
            "sin el registro previo guardado no sale ningún correo, cada entrega se guarda antes del siguiente correo y la reclamación va al final");
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle().Which.DestinatarioEmail.Should().Be($"{Contacto}; {Prl}");
    }

    [Fact]
    public async Task Si_no_se_puede_guardar_el_registro_previo_no_sale_ningun_correo()
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.Add(1);

        var envio = () => Enviar(entorno, [Contacto]);

        await envio.Should().ThrowAsync<InvalidOperationException>();
        entorno.Correo.Entregados.Should().BeEmpty("el correo a un tercero no se deshace: sin registro previo no puede salir");
        entorno.Base.VecesDescartado.Should().Be(1, "el registro añadido no puede quedarse en el contexto del circuito para el siguiente comando");
    }

    [Fact]
    public async Task Sin_usuario_no_sale_ningun_correo_ni_se_guarda_nada()
    {
        var entorno = Construir();
        var sinUsuario = new RegistroEnvioReclamacionService(
            new IntegracionesQueryContextFalso(), entorno.Correo, entorno.Base, new CurrentUserServiceFalso(),
            new CorreoDelActorRealFalso(), entorno.Mediador, NullLogger<RegistroEnvioReclamacionService>.Instance,
            entorno.Base, entorno.Base, entorno.Base,
            new(new Comunicaciones.RegistroExportacionFalso(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso()));

        var resultado = await sinUsuario.EnviarYRegistrarAsync(
            new TitularReclamacion(TitularId, "Refrielectric SL", AmbitoAplicacion.Empresa), [DocumentoId], [Contacto],
            "Asunto", "<p>Cuerpo</p>", CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Reclamacion.SinUsuario");
        entorno.Correo.Entregados.Should().BeEmpty("antes se comprobaba después de enviar: el correo salía sin poder registrarse");
        entorno.Secuencia.Should().BeEmpty();
    }

    // ------------------------------------------------- fallo de guardado tras enviar

    [Fact]
    public async Task Si_falla_el_guardado_de_la_reclamacion_el_reintento_la_registra_sin_volver_a_mandar_el_correo()
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.Add(3); // 1 registro previo, 2 entrega a Contacto, 3 reclamación

        var primero = await Enviar(entorno, [Contacto]);

        primero.Error.Codigo.Should().Be(RegistroEnvioReclamacionService.CodigoRegistroFallido,
            "la pantalla tiene que decir que el correo salió, no un error genérico ni una excepción");
        primero.Error.Mensaje.Should().Contain(
            "Vuelve a enviarla en unos minutos, antes de que pase una hora", "su entrega consta: repetirla en plazo no la manda otra vez");
        entorno.Base.ReclamacionesGuardadas.Should().BeEmpty();
        entorno.Base.VecesDescartado.Should().Be(1);

        var reintento = await Enviar(entorno, [Contacto]);

        reintento.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto], "el reintento no vuelve a mandar el correo a quien ya lo recibió");
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle().Which.DestinatarioEmail.Should().Be(Contacto);
        entorno.Base.EnviosGuardados.Should().ContainSingle("el reintento reanuda el mismo registro previo, no abre otro")
            .Which.ReclamacionDocumentalId.Should().Be(entorno.Base.ReclamacionesGuardadas[0].Id);
    }

    /// <summary>El guardado se confirmó y lo que se perdió fue la respuesta: decir que no se guardó invitaría a repetirla.</summary>
    [Fact]
    public async Task Si_la_reclamacion_quedo_guardada_aunque_fallara_la_respuesta_no_se_devuelve_un_fallo()
    {
        var entorno = Construir();
        entorno.Base.FallarYaGuardado.Add(3); // 1 previo, 2 entrega, 3 reclamación

        (await Enviar(entorno, [Contacto])).EsExitoso.Should().BeTrue();

        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle();
    }

    /// <summary>
    /// Lo que salió consta y el reintento no lo repetiría, pero la ventana en la que lo reconoce se acaba: si se invita cerca
    /// del final, quien lo hace un rato después manda el correo otra vez.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(30, true)]
    [InlineData(-1, false)]
    [InlineData(-119, false)]
    public async Task Solo_se_invita_a_repetirla_si_queda_ventana_de_sobra(int minutosPorEncimaDelMargen, bool invita)
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.Add(3); // 1 previo, 2 entrega, 3 reclamación
        entorno.Base.AlFallarElGuardado = () => entorno.Base.Envejecer(
            RegistroEnvioReclamacionService.VentanaDeReintento - RegistroEnvioReclamacionService.MargenParaInvitar
            - TimeSpan.FromMinutes(minutosPorEncimaDelMargen));

        var resultado = await Enviar(entorno, [Contacto]);

        if (invita)
            resultado.Error.Mensaje.Should().Contain("Vuelve a enviarla en unos minutos, antes de que pase una hora");
        else
            PideQueNoSeRepita(resultado);
        RegistroEnvioReclamacionService.MargenParaInvitar.Should().BeGreaterThan(TimeSpan.FromHours(1), "es el plazo que da el mensaje");
    }

    /// <summary>
    /// La reclamación pudo guardarse, y entonces repetirla sería otra reclamación y otro correo: el mensaje dice que no se sabe y
    /// manda al historial actualizado, sin invitar a repetirla. Si a la ventana del reintento no le queda margen, tampoco aunque
    /// no aparezca.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_no_se_puede_comprobar_si_quedo_registrada_se_dice_y_se_manda_al_historial(bool sinMargen)
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.UnionWith([3, 4]); // 1 previo, 2 entrega, 3 reclamación, 4 la del reintento
        await Enviar(entorno, [Contacto]);
        if (sinMargen)
            entorno.Base.Envejecer(RegistroEnvioReclamacionService.VentanaDeReintento - TimeSpan.FromHours(1));
        entorno.Base.AlFallarElGuardado = () => entorno.Base.FallaAlLeerElRegistro = _ => true;

        var resultado = await Enviar(entorno, [Contacto]);

        entorno.Correo.Entregados.Should().Equal([Contacto], "control: el reintento reanudó el mismo registro previo");
        NoSabeSiQuedoRegistrada(resultado, sinMargen);
    }

    /// <summary>
    /// La reclamación se confirmó, se perdió la respuesta y la comprobación también falló. Seguir una invitación a repetirla
    /// mandaría otro correo: el registro previo ya está cerrado y no lo reanuda nadie.
    /// </summary>
    [Fact]
    public async Task Si_la_reclamacion_quedo_guardada_y_no_se_puede_comprobar_no_se_invita_a_repetirla()
    {
        var entorno = Construir();
        entorno.Base.FallarYaGuardado.Add(3); // 1 previo, 2 entrega, 3 reclamación
        entorno.Base.AlFallarElGuardado = () => entorno.Base.FallaAlLeerElRegistro = _ => true;

        var resultado = await Enviar(entorno, [Contacto]);

        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle("control: la reclamación consta");
        entorno.Base.EnviosGuardados.Should().ContainSingle().Which.EstaRegistrado.Should().BeTrue("control: repetirla sería otro envío");
        NoSabeSiQuedoRegistrada(resultado, sinMargen: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_no_se_puede_comprobar_que_consta_lo_que_salio_no_se_afirma_que_no_se_registro(bool contextoLiberado)
    {
        var entorno = Construir(conBuzon: true);
        entorno.Base.FallarEnGuardado.Add(3); // 1 previo, 2 hilo apuntado, 3 reclamación
        entorno.Base.AlFallarElGuardado = () =>
        {
            entorno.Base.FallaAlLeerElRegistro = _ => true;
            entorno.Base.Liberado = contextoLiberado;
        };

        var resultado = await Enviar(entorno, [Contacto]);

        NoSabeSiQuedoRegistrada(resultado, sinMargen: false);
    }

    /// <summary>
    /// A un destinatario no le llegó y la reclamación que lo diría no se confirma: el mensaje es lo único que lo nombra, tanto si no
    /// se puede comprobar si quedó registrada como si ya no queda ventana para repetirla.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_confirmar_la_reclamacion_el_mensaje_nombra_a_quien_no_le_llego(bool sinPoderComprobar)
    {
        var entorno = Construir();
        entorno.Correo.QueFallan.Add(Prl);
        entorno.Base.FallarEnGuardado.Add(3); // 1 previo, 2 entrega a Contacto, 3 reclamación
        entorno.Base.AlFallarElGuardado = () =>
        {
            if (sinPoderComprobar)
                entorno.Base.FallaAlLeerElRegistro = _ => true;
            else
                entorno.Base.Envejecer(RegistroEnvioReclamacionService.VentanaDeReintento - TimeSpan.FromHours(1));
        };

        var resultado = await Enviar(entorno, [Contacto, Prl]);

        resultado.Error.Mensaje.Should().NotContain(Contacto);
        if (sinPoderComprobar)
        {
            NoSabeSiQuedoRegistrada(resultado, sinMargen: false);
            resultado.Error.Mensaje.Should().Contain($"No la hemos enviado a {Prl}. Actualiza la página", "al actualizarla se pierde el aviso");
            return;
        }

        PideQueNoSeRepita(resultado);
        resultado.Error.Mensaje.Should().EndWith($"No la hemos enviado a {Prl}.");
    }

    /// <summary>
    /// Fallan todos los intentos de apuntar lo que salió, pero el último se confirmó y lo que se perdió fue su respuesta: consta,
    /// y la reclamación se registra.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_ultimo_apunte_se_confirmo_sin_respuesta_la_reclamacion_se_registra(bool conBuzon)
    {
        var entorno = Construir(conBuzon: conBuzon);
        entorno.Base.FallarEnGuardado.UnionWith([2, 3]); // 1 previo, 2 a 4 los intentos de apuntar lo que salió
        entorno.Base.FallarYaGuardado.Add(4);

        var resultado = await Enviar(entorno, [Contacto]);

        resultado.EsExitoso.Should().BeTrue("decir que no consta impediría registrarla, y nadie podría repetirla");
        (entorno.Correo.Entregados.Count + entorno.Mediador.Mensajes.Count).Should().Be(1);
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle();
        entorno.Base.EnviosGuardados.Should().ContainSingle().Which.EstaRegistrado.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_apunte_de_lo_que_salio_falla_una_vez_se_repite_y_el_correo_no(bool conBuzon)
    {
        var entorno = Construir(conBuzon: conBuzon);
        entorno.Base.FallarEnGuardado.Add(2); // 1 previo, 2 lo que salió

        (await Enviar(entorno, [Contacto])).EsExitoso.Should().BeTrue();

        (entorno.Correo.Entregados.Count + entorno.Mediador.Mensajes.Count).Should().Be(1);
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle();
        var guardado = entorno.Base.EnviosGuardados.Should().ContainSingle().Subject;
        guardado.EstaRegistrado.Should().BeTrue();
        if (conBuzon)
            guardado.ConversacionId.Should().Be(entorno.Mediador.UltimaConversacion);
        else
            guardado.Entregados.Should().Equal(Contacto);
    }

    /// <summary>
    /// El registro del correo por el buzón suelta lo cargado y el registro previo no se puede releer, porque la lectura falla o
    /// porque no lo encuentra. Apuntar en la instancia suelta no guardaba nada y se tomaba por hecho.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, int.MaxValue)]
    [InlineData(false, int.MaxValue)]
    public async Task Si_no_se_puede_releer_el_registro_previo_no_se_apunta_en_una_instancia_suelta(bool lanza, int veces)
    {
        var entorno = Construir(conBuzon: true);
        entorno.Mediador.AlEnviar = () =>
        {
            entorno.Base.DescartarCambiosPendientes();
            entorno.Base.FallaAlLeerElRegistro = lectura => lectura <= veces ? lanza : null;
        };

        var resultado = await Enviar(entorno, [Contacto]);

        entorno.Mediador.Mensajes.Should().ContainSingle();
        if (veces == 1)
        {
            resultado.EsExitoso.Should().BeTrue("el segundo intento sí lo encuentra");
            entorno.Base.EnviosGuardados.Should().ContainSingle().Which.ConversacionId.Should().Be(entorno.Mediador.UltimaConversacion);
            entorno.Base.ReclamacionesGuardadas.Should().ContainSingle();
            return;
        }

        PideQueNoSeRepita(resultado);
        entorno.Base.ReclamacionesGuardadas.Should().BeEmpty();
        entorno.Base.EnviosGuardados.Should().ContainSingle().Which.ConversacionId.Should().BeNull("control: el reintento lo volvería a mandar");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_no_se_puede_apuntar_que_el_buzon_lo_mando_no_se_registra_ni_se_invita_a_repetir(bool contextoLiberado)
    {
        var entorno = Construir(conBuzon: true);
        entorno.Base.FallarEnGuardado.UnionWith(Enumerable.Range(2, 20));
        entorno.Mediador.AlEnviar = () => entorno.Base.Liberado = contextoLiberado;

        var resultado = await Enviar(entorno, [Contacto]);

        PideQueNoSeRepita(resultado);
        entorno.Base.ReclamacionesGuardadas.Should().BeEmpty();
        entorno.Mediador.Mensajes.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_no_se_puede_apuntar_una_entrega_por_SMTP_se_dice_a_quien_llego_y_a_quien_no()
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.UnionWith(Enumerable.Range(2, 20));

        var resultado = await Enviar(entorno, [Contacto, Prl]);

        PideQueNoSeRepita(resultado);
        resultado.Error.Mensaje.Should().Contain($"ya ha salido a {Contacto},").And.Contain($"No la hemos enviado a {Prl}.");
        entorno.Correo.Entregados.Should().Equal([Contacto], "sin constancia de lo que sale no se manda nada más");
        entorno.Base.ReclamacionesGuardadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_el_aviso_a_la_conversacion_la_reclamacion_ya_registrada_no_sale_como_fallo()
    {
        var entorno = Construir(conBuzon: true);
        entorno.Mediador.LanzarAlPublicar = true;

        (await Enviar(entorno, [Contacto])).EsExitoso.Should().BeTrue();

        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle();
    }

    private static void PideQueNoSeRepita(Result resultado)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(RegistroEnvioReclamacionService.CodigoRegistroFallido);
        resultado.Error.Mensaje.Should().Contain("ya ha salido").And.Contain("No vuelvas a enviarla, porque podría llegar dos veces")
            .And.NotContainEquivalentOf("vuelve a enviarla");
    }

    private static void NoSabeSiQuedoRegistrada(Result resultado, bool sinMargen)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(RegistroEnvioReclamacionService.CodigoRegistroFallido);
        resultado.Error.Mensaje.Should().Contain("ya ha salido").And.Contain("no hemos podido comprobar si quedó registrada")
            .And.Contain("Actualiza la página y búscala en el historial de reclamaciones", "la lista que ya estaba en pantalla no la enseña")
            .And.Contain(sinMargen ? "no la repitas aunque no aparezca" : "mientras no lo hayas comprobado, no la repitas")
            .And.NotContainEquivalentOf("vuelve a enviarla");
    }

    [Fact]
    public async Task Si_no_se_puede_guardar_una_entrega_el_reintento_no_repite_las_anteriores()
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.UnionWith([3, 4, 5]); // 1 previo, 2 entrega a Contacto, 3 a 5 los intentos de la de Prl

        var primero = await Enviar(entorno, [Contacto, Prl]);

        PideQueNoSeRepita(primero);
        entorno.Correo.Entregados.Should().Equal([Contacto, Prl], "el segundo correo salió; lo que no se guardó fue su entrega");

        var reintento = await Enviar(entorno, [Contacto, Prl]);

        reintento.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto, Prl, Prl],
            "a Contacto no se le repite (su entrega quedó guardada); a Prl sí, porque la suya no llegó a constar");
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle().Which.DestinatarioEmail.Should().Be($"{Contacto}; {Prl}");
    }

    [Fact]
    public async Task Si_la_pantalla_se_retira_tras_el_primer_correo_el_envio_y_su_registro_terminan()
    {
        // El token de la pestaña (ReclamacionesTab._ciclo) se cancela al retirarla. Antes cortaba el guardado con el
        // correo ya entregado: no quedaba registro y el reintento duplicaba el correo.
        using var pantalla = new CancellationTokenSource();
        var entorno = Construir();
        entorno.Correo.AlEntregar = _ => pantalla.Cancel();

        var resultado = await Enviar(entorno, [Contacto, Prl], pantalla.Token);

        resultado.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto, Prl]);
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle();
        entorno.Base.TokensDeGuardado.Skip(1).Should().OnlyContain(t => !t.CanBeCanceled,
            "ningún guardado posterior al primer correo depende del token de la pantalla");
        entorno.Correo.Tokens.Should().OnlyContain(t => !t.CanBeCanceled, "un correo a medio mandar no se corta: podría haber salido sin constar");
    }

    // ---------------------------------------------------------------- fallo de envío

    [Fact]
    public async Task Si_el_SMTP_falla_no_queda_registrada_y_el_reintento_la_manda_de_verdad()
    {
        var entorno = Construir();
        entorno.Correo.QueFallan.Add(Contacto);

        var primero = await Enviar(entorno, [Contacto]);

        primero.Error.Codigo.Should().Be("Reclamacion.EnvioFallido");
        entorno.Base.ReclamacionesGuardadas.Should().BeEmpty("un fallo del correo no deja la reclamación registrada como enviada");
        entorno.Base.EnviosGuardados.Should().ContainSingle().Which.Entregados.Should().BeEmpty();

        entorno.Correo.QueFallan.Clear();
        var reintento = await Enviar(entorno, [Contacto]);

        reintento.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto], "lo que no salió la primera vez sí sale en el reintento");
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle().Which.DestinatarioEmail.Should().Be(Contacto);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tras_la_primera_entrega_una_renovacion_con_otra_fecha_o_Centro_se_envia_a_ambos_destinatarios(bool cambiaFecha)
    {
        var entorno = Construir();
        var plazo = new PlazoReclamado(DocumentoId, new DateOnly(2026, 11, 2), Guid.NewGuid());
        Task<Result> EnviarPlazo(PlazoReclamado actual) => entorno.Servicio.EnviarYRegistrarAsync(
            new TitularReclamacion(TitularId, "Empresa Norte", AmbitoAplicacion.Empresa),
            [DocumentoId], [Contacto, Prl], "Renovación", $"<p>{actual.Fecha:dd/MM/yyyy}</p>", default, plazos: [actual]);

        entorno.Correo.QueFallan.Add(Prl);
        entorno.Base.FallarEnGuardado.Add(3);
        (await EnviarPlazo(plazo)).Error.Codigo.Should().Be(RegistroEnvioReclamacionService.CodigoRegistroFallido);
        entorno.Correo.Entregados.Should().Equal(Contacto);
        entorno.Base.EnviosGuardados.Should().ContainSingle().Which.Entregados.Should().Equal(Contacto);

        entorno.Correo.QueFallan.Clear();
        var nuevo = cambiaFecha ? plazo with { Fecha = plazo.Fecha.AddDays(1) } : plazo with { CentroId = Guid.NewGuid() };
        (await EnviarPlazo(nuevo)).EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto, Contacto, Prl]);

        (await EnviarPlazo(plazo)).EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto, Contacto, Prl, Prl]);
    }

    /// <summary>Los envíos a medias guardados antes de que la huella llevara los plazos se reconocen: solo reclamaban por la fecha propia.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Un_envio_a_medias_sin_plazos_en_su_huella_se_reanuda_si_ningun_Centro_fija_el_plazo(bool conCentro, bool seReanuda)
    {
        var entorno = Construir();
        var anterior = EnvioReclamacion.Iniciar(UsuarioPorDefecto, EnvioReclamacion.CalcularHuellaSinPlazos(
            TitularId, AmbitoAplicacion.Empresa, false, [DocumentoId], [], [Contacto], []), DateTime.UtcNow.AddMinutes(-5));
        anterior.RegistrarEntrega(Contacto, enCopia: false);
        ((IEnvioReclamacionRepository)entorno.Base).Agregar(anterior);
        await ((IUnitOfWork)entorno.Base).SaveChangesAsync(default);

        var resultado = await entorno.Servicio.EnviarYRegistrarAsync(
            new TitularReclamacion(TitularId, "Empresa Norte", AmbitoAplicacion.Empresa), [DocumentoId], [Contacto], "Renovación", "<p>Renovación</p>",
            default, plazos: [new(DocumentoId, new DateOnly(2026, 11, 2), conCentro ? Guid.NewGuid() : null)]);

        resultado.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().HaveCount(seReanuda ? 0 : 1);
        entorno.Base.EnviosGuardados.Should().HaveCount(seReanuda ? 1 : 2);
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle();
    }

    [Fact]
    public void La_huella_sin_plazos_no_coincide_con_ninguna_de_las_que_se_guardan_ahora()
    {
        EnvioReclamacion.CalcularHuella(TitularId, AmbitoAplicacion.Empresa, false, [DocumentoId], [], [Contacto], [])
            .Should().NotBe(EnvioReclamacion.CalcularHuellaSinPlazos(TitularId, AmbitoAplicacion.Empresa, false, [DocumentoId], [], [Contacto], []));
        // La forma guardada por la versión anterior no puede cambiar: es lo que hay en la base.
        EnvioReclamacion.CalcularHuellaSinPlazos(
                new Guid("11111111-1111-1111-1111-111111111111"), AmbitoAplicacion.Cliente, false,
                [new Guid("22222222-2222-2222-2222-222222222222")], [], ["Agenda@cliente.test"], [])
            .Should().Be("eeea2e44ed0572858a6e3003d2e54397cc12120f95f8ba0f8dbcfd4d43cbcd4d");
    }

    [Fact]
    public async Task Tras_un_envio_parcial_el_reintento_solo_manda_a_quien_le_fallo()
    {
        var entorno = Construir();
        entorno.Correo.QueFallan.Add(Prl);
        entorno.Base.FallarEnGuardado.Add(3); // 1 previo, 2 entrega a Contacto, 3 reclamación (parcial)

        var primero = await Enviar(entorno, [Contacto, Prl]);

        primero.Error.Mensaje.Should().Contain("Vuelve a enviarla en unos minutos, antes de que pase una hora")
            .And.EndWith($"No la hemos enviado a {Prl}.", "si nadie la repite, nada más dice que no la recibió").And.NotContain(Contacto);

        entorno.Correo.QueFallan.Clear();
        var reintento = await Enviar(entorno, [Contacto, Prl]);

        reintento.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto, Prl]);
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle().Which.DestinatarioEmail.Should().Be($"{Contacto}; {Prl}");
    }

    // ---------------------------------------------------------------- límites de la idempotencia

    [Fact]
    public async Task Una_reclamacion_ya_registrada_que_se_vuelve_a_enviar_sale_otra_vez()
    {
        // «Reclamar de nuevo» es una reclamación nueva: solo se reanuda un envío pendiente, nunca uno ya registrado.
        var entorno = Construir();

        await Enviar(entorno, [Contacto]);
        var otra = await Enviar(entorno, [Contacto]);

        otra.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto, Contacto]);
        entorno.Base.ReclamacionesGuardadas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Otra_reclamacion_distinta_no_reanuda_el_envio_pendiente_de_la_primera()
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.Add(3);

        await Enviar(entorno, [Contacto]);
        var otra = await Enviar(entorno, [Contacto], documentoId: Guid.NewGuid());

        otra.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto, Contacto], "son documentos distintos: es otro correo");
        entorno.Base.EnviosGuardados.Should().HaveCount(2);
    }

    [Fact]
    public async Task El_envio_pendiente_de_otro_usuario_no_se_reanuda()
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.Add(3);
        await Enviar(entorno, [Contacto]);

        var otroUsuario = new RegistroEnvioReclamacionService(
            new IntegracionesQueryContextFalso(), entorno.Correo, entorno.Base, new CurrentUserServiceFalso(Guid.NewGuid()),
            new CorreoDelActorRealFalso(), entorno.Mediador, NullLogger<RegistroEnvioReclamacionService>.Instance,
            entorno.Base, entorno.Base, entorno.Base,
            new(new Comunicaciones.RegistroExportacionFalso(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso()));
        await otroUsuario.EnviarYRegistrarAsync(
            new TitularReclamacion(TitularId, "Refrielectric SL", AmbitoAplicacion.Empresa), [DocumentoId], [Contacto],
            "Documentación pendiente", "<p>Nos faltan los EPI.</p>", CancellationToken.None);

        entorno.Correo.Entregados.Should().Equal([Contacto, Contacto]);
    }

    [Fact]
    public async Task Un_envio_pendiente_fuera_de_la_ventana_de_reintento_no_se_reanuda()
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.Add(3); // 1 previo, 2 entrega, 3 reclamación
        await Enviar(entorno, [Contacto]);
        entorno.Base.Envejecer(RegistroEnvioReclamacionService.VentanaDeReintento + TimeSpan.FromHours(1));

        var tardio = await Enviar(entorno, [Contacto]);

        tardio.EsExitoso.Should().BeTrue();
        entorno.Correo.Entregados.Should().Equal([Contacto, Contacto],
            "pasada la ventana, el envío pendiente ya no cuenta como el mismo intento: sale otro correo");
        entorno.Base.EnviosGuardados.Should().HaveCount(2);
    }

    [Fact]
    public void La_huella_no_depende_del_orden_ni_de_las_mayusculas_y_si_de_lo_que_se_reclama()
    {
        var otroDocumento = Guid.NewGuid();
        string Huella(Guid[] documentos, string[] destinatarios, string[]? copia = null) =>
            EnvioReclamacion.CalcularHuella(TitularId, AmbitoAplicacion.Empresa, false, documentos, [], destinatarios, copia ?? []);

        Huella([DocumentoId, otroDocumento], [Contacto, Prl])
            .Should().Be(Huella([otroDocumento, DocumentoId], [Prl.ToUpperInvariant(), Contacto]));
        Huella([DocumentoId], [Contacto]).Should().NotBe(Huella([DocumentoId], [Prl]));
        Huella([DocumentoId], [Contacto]).Should().NotBe(Huella([DocumentoId], [Contacto], [Prl]), "la copia también forma parte del correo");
        Huella([DocumentoId], [Contacto]).Should().NotBe(
            EnvioReclamacion.CalcularHuella(TitularId, AmbitoAplicacion.Empresa, true, [DocumentoId], [], [Contacto], []),
            "a la Empresa empleadora se le reclama otra cosa");
    }

    // ---------------------------------------------------------------- buzón conectado

    internal static async Task<(ConexionIntegracion Conexion, EnviarMensajeNuevoCommand Mensaje, Guid EnvioId)>
        PrepararSalidaDeReclamacionAsync()
    {
        var entorno = Construir(conBuzon: true);
        var conexion = entorno.Integraciones.ConexionesLista.Single().Verificada();
        (await Enviar(entorno, [Contacto])).EsExitoso.Should().BeTrue();
        return (conexion, entorno.Mediador.Mensajes.Single(), entorno.Base.EnviosGuardados.Single().Id);
    }

    [Fact]
    public async Task Por_buzon_conectado_el_reintento_tras_un_fallo_de_guardado_no_vuelve_a_mandar_el_mensaje()
    {
        using var pantalla = new CancellationTokenSource();
        var entorno = Construir(conBuzon: true);
        entorno.Base.FallarEnGuardado.Add(3); // 1 previo, 2 hilo apuntado, 3 reclamación

        var primero = await Enviar(entorno, [Contacto], pantalla.Token);
        var reintento = await Enviar(entorno, [Contacto]);

        primero.Error.Codigo.Should().Be(RegistroEnvioReclamacionService.CodigoRegistroFallido);
        reintento.EsExitoso.Should().BeTrue();
        entorno.Mediador.Mensajes.Should().ContainSingle("el buzón ya lo mandó: el reintento solo lo registra");
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle()
            .Which.ConversacionId.Should().Be(entorno.Mediador.UltimaConversacion);
        entorno.Mediador.TokenDelMensaje.CanBeCanceled.Should().BeFalse();
    }

    /// <summary>
    /// El correo salió por el buzón y no consta en ninguna conversación, o su registro soltó lo que el circuito tenía cargado:
    /// si después falla guardar la reclamación, el reintento la registra sin volver a enviarla.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task El_reintento_no_reenvia_aunque_el_correo_no_conste_o_su_registro_soltara_lo_cargado(bool sinConversacion, bool sueltaLoCargado)
    {
        var entorno = Construir(conBuzon: true);
        entorno.Mediador.SinConversacion = sinConversacion;
        if (sueltaLoCargado)
            entorno.Mediador.AlEnviar = entorno.Base.DescartarCambiosPendientes;
        entorno.Base.FallarEnGuardado.Add(3); // 1 previo, 2 conversación apuntada, 3 reclamación

        var primero = await Enviar(entorno, [Contacto]);
        var reintento = await Enviar(entorno, [Contacto]);

        primero.Error.Codigo.Should().Be(RegistroEnvioReclamacionService.CodigoRegistroFallido);
        reintento.EsExitoso.Should().BeTrue();
        entorno.Mediador.Mensajes.Should().ContainSingle("el correo ya salió");
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle()
            .Which.ConversacionId.Should().Be(sinConversacion ? null : entorno.Mediador.UltimaConversacion);
    }

    [Fact]
    public async Task Un_buzon_conectado_entre_un_intento_por_SMTP_y_su_reintento_no_cambia_de_carril()
    {
        var entorno = Construir();
        entorno.Base.FallarEnGuardado.UnionWith([3, 4, 5]); // 1 previo, 2 entrega a Contacto, 3 a 5 los intentos de la de Prl

        var primero = await Enviar(entorno, [Contacto, Prl]);
        entorno.Integraciones.ConexionesLista.Add(new ConexionIntegracion("buzon@tenant.example", "Buzón genérico del tenant"));
        var reintento = await Enviar(entorno, [Contacto, Prl]);

        primero.Error.Codigo.Should().Be(RegistroEnvioReclamacionService.CodigoRegistroFallido);
        reintento.EsExitoso.Should().BeTrue();
        entorno.Mediador.Mensajes.Should().BeEmpty("por el buzón saldría a todos otra vez, también a quien ya consta que lo recibió");
        entorno.Correo.Entregados.Should().Equal([Contacto, Prl, Prl]);
    }

    [Fact]
    public async Task Si_el_comando_del_buzon_falla_se_descarta_lo_rastreado_y_no_queda_registrada()
    {
        var entorno = Construir(conBuzon: true);
        entorno.Mediador.Fallo = Error.Crear("ConexionIntegracion.NoDisponible", "El buzón no está disponible.");

        var primero = await Enviar(entorno, [Contacto]);

        primero.Error.Codigo.Should().Be("ConexionIntegracion.NoDisponible", "el fallo del buzón llega tal cual a la pantalla");
        entorno.Base.VecesDescartado.Should().Be(1,
            "lo que el comando del buzón dejó rastreado no puede viajar en el guardado de otra operación del mismo circuito");
        entorno.Base.ReclamacionesGuardadas.Should().BeEmpty("un fallo del envío nunca la registra");
        entorno.Correo.Entregados.Should().BeEmpty("el buzón conectado no cae al SMTP tras un fallo");

        entorno.Mediador.Fallo = null;
        var reintento = await Enviar(entorno, [Contacto]);

        reintento.EsExitoso.Should().BeTrue();
        entorno.Mediador.Mensajes.Should().HaveCount(2, "sin hilo apuntado, el reintento vuelve a mandarlo por el buzón");
        entorno.Base.ReclamacionesGuardadas.Should().ContainSingle()
            .Which.ConversacionId.Should().Be(entorno.Mediador.UltimaConversacion);
    }

    [Fact]
    public async Task Si_el_comando_del_buzon_lanza_se_descarta_lo_rastreado_y_la_excepcion_sube()
    {
        var entorno = Construir(conBuzon: true);
        entorno.Mediador.Lanzar = true;

        var envio = () => Enviar(entorno, [Contacto]);

        await envio.Should().ThrowAsync<InvalidOperationException>();
        entorno.Base.VecesDescartado.Should().Be(1);
        entorno.Base.ReclamacionesGuardadas.Should().BeEmpty();
    }

    // ================================================================ dobles

    /// <summary>
    /// Contexto de persistencia falso: lo agregado o modificado se escribe en «lo guardado» solo si el guardado no
    /// falla; descartar suelta lo rastreado, y lo que se vuelve a leer sale de lo guardado, como tras ChangeTracker.Clear.
    /// </summary>
    private sealed class BaseFalsa(List<string> secuencia)
        : IUnitOfWork, IDescarteCambiosPendientes, IEnvioReclamacionRepository, IReclamacionDocumentalRepository
    {
        private readonly List<EnvioReclamacion> _enviosRastreados = [];
        private readonly List<ReclamacionDocumental> _reclamacionesPorGuardar = [];
        private readonly Dictionary<Guid, EnvioReclamacion> _enviosGuardados = [];
        private int _guardados;

        public HashSet<int> FallarEnGuardado { get; } = [];

        /// <summary>Guardados que se confirman y cuya respuesta se pierde.</summary>
        public HashSet<int> FallarYaGuardado { get; } = [];

        public Action? AlFallarElGuardado { get; set; }

        /// <summary>Por cada lectura del registro previo desde que se fija (1 = la primera de ellas): true lanza, false no lo encuentra, null lo lee.</summary>
        public Func<int, bool?>? FallaAlLeerElRegistro { get; set; }

        /// <summary>El circuito se cerró: el contexto lanza en cualquier operación, también al descartar.</summary>
        public bool Liberado { get; set; }

        private int _lecturasDelRegistro;
        public List<CancellationToken> TokensDeGuardado { get; } = [];
        public List<ReclamacionDocumental> ReclamacionesGuardadas { get; } = [];
        public IReadOnlyCollection<EnvioReclamacion> EnviosGuardados => _enviosGuardados.Values;
        public int VecesDescartado { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Liberado, this);
            // Sin nada rastreado no hay guardado: el contexto real no escribe nada, y contarlo escondería que se perdió.
            if (_enviosRastreados.Count == 0 && _reclamacionesPorGuardar.Count == 0)
                return Task.FromResult(0);

            _guardados++;
            TokensDeGuardado.Add(cancellationToken);
            if (FallarEnGuardado.Contains(_guardados))
            {
                AlFallarElGuardado?.Invoke();
                throw new InvalidOperationException("La base no responde.");
            }

            secuencia.Add(_reclamacionesPorGuardar.Count > 0 ? "guardado(envio+reclamacion)" : "guardado(envio)");
            foreach (var envio in _enviosRastreados)
                _enviosGuardados[envio.Id] = Copiar(envio);
            ReclamacionesGuardadas.AddRange(_reclamacionesPorGuardar);
            _reclamacionesPorGuardar.Clear();
            if (!FallarYaGuardado.Contains(_guardados))
                return Task.FromResult(1);

            AlFallarElGuardado?.Invoke();
            return Task.FromException<int>(new TimeoutException("La base no respondió a tiempo."));
        }

        public void DescartarCambiosPendientes()
        {
            ObjectDisposedException.ThrowIf(Liberado, this);
            VecesDescartado++;
            _enviosRastreados.Clear();
            _reclamacionesPorGuardar.Clear();
        }

        public Task<EnvioReclamacion?> ObtenerPendienteAsync(
            Guid usuarioId, string huella, DateTime iniciadoDesdeUtc, CancellationToken cancellationToken)
        {
            var guardado = _enviosGuardados.Values
                .Where(e => e.UsuarioId == usuarioId && e.Huella == huella && !e.EstaRegistrado && e.IniciadoEnUtc >= iniciadoDesdeUtc)
                .OrderByDescending(e => e.IniciadoEnUtc)
                .FirstOrDefault();
            return LeerAsync(guardado);
        }

        public Task<EnvioReclamacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            LeerAsync(_enviosGuardados.GetValueOrDefault(id));

        private Task<EnvioReclamacion?> LeerAsync(EnvioReclamacion? guardado)
        {
            ObjectDisposedException.ThrowIf(Liberado, this);
            var falla = FallaAlLeerElRegistro?.Invoke(++_lecturasDelRegistro);
            return falla switch
            {
                true => Task.FromException<EnvioReclamacion?>(new TimeoutException("La base no responde.")),
                false => Task.FromResult<EnvioReclamacion?>(null),
                null => Task.FromResult(Rastrear(guardado))
            };
        }

        private EnvioReclamacion? Rastrear(EnvioReclamacion? guardado)
        {
            if (guardado is null)
                return null;

            // Resolución de identidad: si sigue rastreado, es esa instancia; si no, una lectura nueva de lo guardado.
            var rastreado = _enviosRastreados.FirstOrDefault(e => e.Id == guardado.Id);
            if (rastreado is not null)
                return rastreado;

            var leido = Copiar(guardado);
            _enviosRastreados.Add(leido);
            return leido;
        }

        public void Agregar(EnvioReclamacion envio) => _enviosRastreados.Add(envio);

        /// <summary>Retrasa el inicio de lo ya guardado, como si el intento anterior hubiera sido hace <paramref name="antiguedad"/>.</summary>
        public void Envejecer(TimeSpan antiguedad)
        {
            foreach (var envio in _enviosGuardados.Values)
                Fijar(envio, nameof(EnvioReclamacion.IniciadoEnUtc), envio.IniciadoEnUtc - antiguedad);
            _enviosRastreados.Clear();
        }

        public void Agregar(ReclamacionDocumental reclamacion) => _reclamacionesPorGuardar.Add(reclamacion);

        private static EnvioReclamacion Copiar(EnvioReclamacion origen)
        {
            var copia = EnvioReclamacion.Iniciar(origen.UsuarioId, origen.Huella, origen.IniciadoEnUtc);
            Fijar(copia, nameof(Entity.Id), origen.Id);
            if (origen.ContenidoInicial is { } contenido) copia.FijarContenidoInicial(contenido);
            Fijar(copia, nameof(EnvioReclamacion.ConversacionId), origen.ConversacionId);
            Fijar(copia, nameof(EnvioReclamacion.ReclamacionDocumentalId), origen.ReclamacionDocumentalId);
            foreach (var d in origen.Entregados)
                copia.RegistrarEntrega(d, enCopia: false);
            foreach (var d in origen.EntregadosEnCopia)
                copia.RegistrarEntrega(d, enCopia: true);
            return copia;
        }

        private static void Fijar(EnvioReclamacion envio, string propiedad, object? valor)
        {
            var tipo = typeof(EnvioReclamacion);
            PropertyInfo? info = null;
            while (info?.SetMethod is null && tipo is not null)
            {
                info = tipo.GetProperty(propiedad, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                tipo = tipo.BaseType;
            }

            info!.SetValue(envio, valor);
        }
    }

    [Fact]
    public async Task Un_reintento_con_otro_idioma_conserva_el_contenido_inicial_incluso_en_copia()
    {
        var entorno = Construir();
        Task<Result> Intento(string asunto, string cuerpo, IdiomaPreferido idioma) =>
            entorno.Servicio.EnviarYRegistrarAsync(
                new TitularReclamacion(TitularId, "Refrielectric SL", AmbitoAplicacion.Empresa),
                [DocumentoId], [Contacto, Prl], asunto, cuerpo, default,
                enCopia: ["copia@example.test"], idioma: idioma);
        entorno.Correo.QueFallan.Add(Prl);
        entorno.Correo.QueFallan.Add("copia@example.test");
        entorno.Base.FallarEnGuardado.Add(3); // Queda pendiente el registro tras la primera entrega.
        (await Intento("Inicial", "<p>Gràcies</p>", IdiomaPreferido.Catalan)).EsFallido.Should().BeTrue();
        entorno.Correo.QueFallan.Clear();
        (await Intento("Otro", "<p>Gracias</p>", IdiomaPreferido.Espanol)).EsExitoso.Should().BeTrue();
        entorno.Correo.Contenido[Prl].Should().Be(("Inicial", "<p>Gràcies</p>"));
        entorno.Correo.Contenido["copia@example.test"].Cuerpo.Should().Contain("Còpia informativa").And.EndWith("<p>Gràcies</p>");
        entorno.Correo.Entregados.Count(d => d == Contacto).Should().Be(1);
    }

    private sealed class CorreoFalso(List<string> secuencia) : IEmailService
    {
        public Dictionary<string, (string Asunto, string Cuerpo)> Contenido { get; } = [];
        public List<string> Entregados { get; } = [];
        public HashSet<string> QueFallan { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public Action<string>? AlEntregar { get; set; }

        public Task<Result> EnviarAsync(
            string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo,
            string? responderA = null, CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            Contenido[destinatarioEmail] = (asunto, cuerpoHtml);
            if (QueFallan.Contains(destinatarioEmail))
                return Task.FromResult(Result.Fallo(Error.Crear("Correo.EnvioFallido", "SMTP no disponible.")));

            secuencia.Add($"correo({destinatarioEmail})");
            Entregados.Add(destinatarioEmail);
            AlEntregar?.Invoke(destinatarioEmail);
            return Task.FromResult(Result.Exito());
        }
    }

    private sealed class CorreoDelActorRealFalso : ICorreoDelActorReal
    {
        public Task<string?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("marta@operador.example");
    }

    private sealed class MediadorFalso(List<string> secuencia) : IMediator
    {
        public List<EnviarMensajeNuevoCommand> Mensajes { get; } = [];
        public Guid UltimaConversacion { get; private set; }
        public CancellationToken TokenDelMensaje { get; private set; }
        public Error? Fallo { get; set; }
        public bool Lanzar { get; set; }
        public bool LanzarAlPublicar { get; set; }
        public bool SinConversacion { get; set; }
        public Action? AlEnviar { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not EnviarMensajeNuevoCommand mensaje)
                throw new NotSupportedException($"El doble no cubre {request.GetType().Name}.");

            secuencia.Add("mensaje");
            Mensajes.Add(mensaje);
            TokenDelMensaje = cancellationToken;
            if (Lanzar)
                throw new InvalidOperationException("Graph no responde.");
            if (Fallo is not null)
                return Task.FromResult((TResponse)(object)Result.Fallo<Guid>(Fallo));

            AlEnviar?.Invoke();
            UltimaConversacion = SinConversacion ? EnviarMensajeNuevoCommand.SinConversacion : Guid.NewGuid();
            return Task.FromResult((TResponse)(object)Result.Exito(UltimaConversacion));
        }

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification =>
            LanzarAlPublicar ? Task.FromException(new InvalidOperationException("La línea temporal no responde.")) : Task.CompletedTask;

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
