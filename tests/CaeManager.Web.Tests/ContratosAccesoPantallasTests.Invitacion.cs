using System.Security.Claims;
using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public partial class ContratosAccesoPantallasTests
{
    private const string Invitacion = "[data-pieza=invitacion-alta]";
    private const string EnviarInvitacion = "Enviar invitación al alta";
    private const string ReintentarInvitacion = "Reintentar el envío de la invitación";

    private static MediadorDePrueba ConInvitacion(EstadoInvitacionAltaTecDto? datos) => new()
    {
        Contratos = [SinVincular()],
        LeerInvitacionAsync = _ => Task.FromResult(datos),
    };

    private static Task AbrirInvitacionAsync(IRenderedComponent<ContratoAccesoDetalle> cut) =>
        cut.Find($"{Invitacion} button").ClickAsync(new MouseEventArgs());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_la_opcion_apagada_no_hay_aviso_ni_accion_de_invitacion_y_se_puede_vincular(bool sinContacto)
    {
        var mediador = ConInvitacion(new(null, null, sinContacto, PuedeEnviar: false, Habilitada: false));
        var cut = DetalleSinVincular(mediador);

        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().ContainSingle();
        cut.FindAll(Invitacion).Should().BeEmpty();
        await AbrirVincularAsync(cut);
        PrincipalDelDialogo(cut).HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void Si_la_consulta_no_esta_disponible_la_ficha_no_muestra_estado_ni_accion_de_invitacion()
    {
        var mediador = ConInvitacion(null);
        var cut = DetalleSinVincular(mediador);

        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().ContainSingle();
        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("Montajes Moncayo");
        cut.FindAll(Invitacion).Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_un_envio_fallido_sin_estado_disponible_solo_se_muestra_el_aviso_neutro()
    {
        var mediador = ConInvitacion(new(EstadoInvitacionAltaTecInbound.Fallida, Guid.NewGuid(), false, true, Habilitada: true));
        mediador.InvitarAsync = _ => Task.FromResult(Result.Fallo(Error.Crear("CotejoCif.LimiteSuperado", "interno")));
        var cut = DetalleSinVincular(mediador);
        await AbrirInvitacionAsync(cut);
        mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(null);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle();
        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().HaveCount(2);
        cut.Find($"{Invitacion} [role=alert]").TextContent.Should().Be("El envío de invitaciones no está disponible para este contrato.");
        cut.FindAll($"{Invitacion} [role=status]").Should().BeEmpty();
        cut.FindAll($"{Invitacion} button").Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void El_rol_de_consulta_omite_la_consulta_de_invitacion()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        var mediador = Preparar(ConInvitacion(new(null, null, false, true, Habilitada: true)));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("Montajes Moncayo");
        cut.FindAll(Invitacion).Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "se creó sin un correo de contacto válido")]
    [InlineData("ca-ES", "es va crear sense un correu de contacte vàlid")]
    public void Sin_correo_de_contacto_se_explica_el_motivo_sin_ofrecer_envio(string cultura, string motivo)
    {
        using var _ = new CulturaTemporal(cultura);
        var cut = DetalleSinVincular(ConInvitacion(new(null, null, true, false, Habilitada: true)));
        cut.Find($"{Invitacion} [role=note]").TextContent.Should().Contain(motivo);
        cut.FindAll($"{Invitacion} button").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", MotivoSinInvitacionAltaTec.EmpresaFuera, null, "ya no está en el contrato de acceso")]
    [InlineData("ca-ES", MotivoSinInvitacionAltaTec.EmpresaFuera, null, "ja no és al contracte d’accés")]
    [InlineData("es-ES", MotivoSinInvitacionAltaTec.SinIdentificacionFiscal, null, "no tiene una identificación fiscal válida o no puedes verla")]
    [InlineData("ca-ES", MotivoSinInvitacionAltaTec.SinIdentificacionFiscal, EstadoInvitacionAltaTecInbound.Pendiente, "no té una identificació fiscal vàlida o no la pots veure")]
    [InlineData("es-ES", MotivoSinInvitacionAltaTec.SinIdentificacionFiscal, EstadoInvitacionAltaTecInbound.Fallida, "no tiene una identificación fiscal válida o no puedes verla")]
    public void Si_no_se_puede_invitar_la_ficha_dice_que_falta(
        string cultura, MotivoSinInvitacionAltaTec motivo, EstadoInvitacionAltaTecInbound? estado, string texto)
    {
        using var _ = new CulturaTemporal(cultura);
        var cut = DetalleSinVincular(ConInvitacion(new(estado, estado is null ? null : Guid.NewGuid(), false, false, Habilitada: true, motivo)));
        cut.Find($"{Invitacion} [role=note]").TextContent.Should().Contain(texto);
        cut.FindAll($"{Invitacion} button").Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoInvitacionAltaTecInbound.Enviada, true)]
    [InlineData(EstadoInvitacionAltaTecInbound.ResultadoIncierto, true)]
    [InlineData(null, false)]
    public void El_motivo_no_se_dice_si_la_invitacion_ya_salio_o_la_opcion_esta_apagada(EstadoInvitacionAltaTecInbound? estado, bool habilitada)
    {
        var cut = DetalleSinVincular(ConInvitacion(new(estado, Guid.NewGuid(), true, false, habilitada, MotivoSinInvitacionAltaTec.EmpresaFuera)));
        cut.FindAll($"{Invitacion} [role=note]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Una_invitacion_pendiente_sin_posibilidad_de_envio_no_se_muestra(bool habilitada)
    {
        var cut = DetalleSinVincular(ConInvitacion(new(EstadoInvitacionAltaTecInbound.Pendiente, Guid.NewGuid(), false, false, habilitada)));
        cut.FindAll(Invitacion).Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoInvitacionAltaTecInbound.Enviada, true, true, "Se ha enviado la invitación")]
    [InlineData(EstadoInvitacionAltaTecInbound.Enviada, false, false, "Se ha enviado la invitación")]
    [InlineData(EstadoInvitacionAltaTecInbound.ResultadoIncierto, true, true, "Para evitar duplicados")]
    [InlineData(EstadoInvitacionAltaTecInbound.ResultadoIncierto, false, false, "Para evitar duplicados")]
    [InlineData(EstadoInvitacionAltaTecInbound.Fallida, false, true, "No se ha podido enviar")]
    public void El_estado_no_basta_para_ofrecer_un_reenvio(EstadoInvitacionAltaTecInbound estado, bool puedeEnviar, bool habilitada, string texto)
    {
        var cut = DetalleSinVincular(ConInvitacion(new(estado, Guid.NewGuid(), false, puedeEnviar, habilitada)));
        cut.Find(Invitacion).TextContent.Should().Contain(texto);
        cut.FindAll($"{Invitacion} button").Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, EnviarInvitacion)]
    [InlineData(EstadoInvitacionAltaTecInbound.Pendiente, EnviarInvitacion)]
    [InlineData(EstadoInvitacionAltaTecInbound.Fallida, ReintentarInvitacion)]
    public async Task Solo_el_reintento_confirmado_de_una_fallida_lleva_su_version(EstadoInvitacionAltaTecInbound? estado, string accion)
    {
        var version = Guid.NewGuid();
        var mediador = ConInvitacion(new(estado, estado is null ? null : version, false, true, Habilitada: true));
        var cut = DetalleSinVincular(mediador);
        cut.Find($"{Invitacion} button").TextContent.Trim().Should().Be(accion);
        await AbrirInvitacionAsync(cut);
        PrincipalDelDialogo(cut).TextContent.Trim().Should().Be(accion);
        cut.Find(".modal-cuerpo").TextContent.Should().Contain("Montajes Moncayo").And.NotContain("@");
        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().BeEmpty();

        mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(
            new(EstadoInvitacionAltaTecInbound.Enviada, Guid.NewGuid(), false, false, Habilitada: true));
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle().Which;
        comando.ContratoAccesoId.Should().Be(ContratoId);
        comando.Version.Should().Be(VersionContrato);
        comando.VersionInvitacionParaReintento.Should().Be(estado == EstadoInvitacionAltaTecInbound.Fallida ? version : null);
        cut.Find(Invitacion).TextContent.Should().Contain("Se ha enviado la invitación");
        cut.FindAll($"{Invitacion} button").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", EnviarInvitacion, "Cancelar el envío", "La invitación no vincula el contrato", "No podemos confirmar si se ha enviado")]
    [InlineData("ca-ES", "Envia la invitació a l’alta", "Cancel·la l’enviament", "La invitació no vincula el contracte", "No podem confirmar si s’ha enviat")]
    public async Task La_confirmacion_y_el_resultado_incierto_se_localizan_sin_ofrecer_reenvio(
        string cultura, string enviar, string cancelar, string explicacion, string incierta)
    {
        using var _ = new CulturaTemporal(cultura);
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.InvitarAsync = c => Task.FromResult(Result.Fallo(Error.Crear("InvitacionAltaTec.ResultadoIncierto", "interno")));
        var cut = DetalleSinVincular(mediador);
        cut.Find($"{Invitacion} button").TextContent.Trim().Should().Be(enviar);
        await AbrirInvitacionAsync(cut);
        BotonesDelPie(cut).Should().Equal(cancelar, enviar);
        cut.Find(".modal-cuerpo").TextContent.Should().Contain(explicacion);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.Find(Invitacion).TextContent.Should().Contain(incierta);
        cut.FindAll($"{Invitacion} button").Should().ContainSingle().Which.TextContent.Should().NotContain(enviar);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "La invitación al alta no se ha enviado.", "Actualiza la ficha para consultar el estado de la invitación.", "Actualizar la ficha")]
    [InlineData("ca-ES", "La invitació a l’alta no s’ha enviat.", "Actualitza la fitxa per consultar l’estat de la invitació.", "Actualitza la fitxa")]
    public async Task Una_excepcion_del_comando_pide_actualizar_y_la_relectura_decide_si_se_puede_enviar(
        string cultura, string pendiente, string aviso, string actualizar)
    {
        using var _ = new CulturaTemporal(cultura);
        var mediador = ConInvitacion(new(EstadoInvitacionAltaTecInbound.Pendiente, Guid.NewGuid(), false, true, Habilitada: true));
        mediador.InvitarAsync = c => throw new InvalidOperationException();
        var cut = DetalleSinVincular(mediador);
        cut.Find($"{Invitacion} [role=status]").TextContent.Should().Be(pendiente);
        await AbrirInvitacionAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.Find($"{Invitacion} [role=alert]").TextContent.Should().Be(aviso);
        var boton = cut.FindAll($"{Invitacion} button").Should().ContainSingle().Which;
        boton.TextContent.Trim().Should().Be(actualizar);
        await boton.ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle();
        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().HaveCount(2);
        cut.Find($"{Invitacion} [role=status]").TextContent.Should().Be(pendiente);
        cut.FindAll($"{Invitacion} [role=alert]").Should().BeEmpty();
    }

    [Theory]
    [InlineData("InvitacionAltaTec.Coincidencia")]
    [InlineData("CotejoCif.LimiteSuperado")]
    [InlineData("InvitacionAltaTec.CifInvalido")]
    public async Task El_error_de_cotejo_es_neutro_y_no_expone_la_respuesta_del_comando(string codigo)
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.InvitarAsync = _ => Task.FromResult(Result.Fallo(Error.Crear(codigo, "Tiene cuenta en TALVEG")));
        var cut = DetalleSinVincular(mediador);
        await AbrirInvitacionAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.Find($"{Invitacion} [role=alert]").TextContent.Should().Be("No se ha podido completar la solicitud. Revisa los datos del contrato antes de continuar.");
        cut.Markup.Should().NotContain("Tiene cuenta en TALVEG");
    }

    [Fact]
    public async Task Si_se_pierde_la_escritura_con_el_dialogo_abierto_la_confirmacion_local_no_envia_el_comando()
    {
        var rol = new Claim(ClaimTypes.Role, Roles.GestorCae);
        var identidad = new ClaimsIdentity([rol], "test");
        var estado = Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identidad)));
        var mediador = Preparar(ConInvitacion(new(null, null, false, true, Habilitada: true)));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.AddCascadingValue(estado).Add(c => c.Id, ContratoId)));
        await AbrirInvitacionAsync(cut);

        identidad.RemoveClaim(identidad.FindFirst(ClaimTypes.Role)!);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll(Invitacion).Should().BeEmpty();
    }

    [Theory]
    [InlineData("AutorizacionInbound.SinCapacidad")]
    [InlineData("ContratoAcceso.NoEncontrado")]
    [InlineData("Autorizacion.SoloLectura")]
    public async Task Perder_el_permiso_al_confirmar_retira_el_reintento_aunque_la_lectura_anterior_lo_permitiera(string codigo)
    {
        var mediador = ConInvitacion(new(EstadoInvitacionAltaTecInbound.Fallida, Guid.NewGuid(), false, true, Habilitada: true));
        mediador.InvitarAsync = _ => Task.FromResult(Result.Fallo(Error.Crear(codigo, "interno")));
        var cut = DetalleSinVincular(mediador);
        await AbrirInvitacionAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.Find(Invitacion).TextContent.Should().Contain("no está disponible");
        cut.FindAll($"{Invitacion} button").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Actualizar la ficha");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Perder_la_escritura_con_el_mismo_Id_retira_la_accion_y_relee_una_sola_vez(bool fallaLaRelectura)
    {
        var identidad = new ClaimsIdentity([new Claim(ClaimTypes.Role, Roles.GestorCae)], "test");
        var estado = Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identidad)));
        var falla = false;
        var mediador = Preparar(new MediadorDePrueba
        {
            LeerContratoAsync = _ => falla ? throw new InvalidOperationException() : Task.FromResult<ContratoAccesoDto?>(SinVincular()),
            LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(new(null, null, false, true, Habilitada: true)),
        });
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.AddCascadingValue(estado).Add(c => c.Id, ContratoId)));
        await AbrirInvitacionAsync(cut);
        PrincipalDelDialogo(cut).TextContent.Trim().Should().Be(EnviarInvitacion);

        identidad.RemoveClaim(identidad.FindFirst(ClaimTypes.Role)!);
        identidad.AddClaim(new Claim(ClaimTypes.Role, Roles.Consulta));
        falla = fallaLaRelectura;
        cut.Render(p => p.Add(c => c.Id, ContratoId));
        Cargada(cut);
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Select(q => q.Id).Should().Equal(ContratoId, ContratoId);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll(Invitacion).Should().BeEmpty();
        if (fallaLaRelectura)
            cut.Markup.Should().Contain("No se pudieron cargar los contratos de acceso");
        else
            cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("Montajes Moncayo");

        cut.Render(p => p.Add(c => c.Id, ContratoId));
        Cargada(cut);
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2);
        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().ContainSingle();
        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().BeEmpty();
        cut.FindAll(Invitacion).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_falla_la_consulta_se_puede_actualizar_y_la_lectura_tardia_no_habilita_otro_contrato(bool fallaEnOtro)
    {
        var otro = Guid.NewGuid();
        var mediador = ConInvitacion(null);
        mediador.Contratos = [SinVincular(), Contrato(id: otro, vinculado: false)];
        mediador.LeerInvitacionAsync = _ => throw new InvalidOperationException();
        var cut = DetalleSinVincular(mediador);
        cut.Find($"{Invitacion} [role=alert]").TextContent.Should().Contain("No se ha podido consultar");
        cut.Find("button.boton-primario").TextContent.Trim().Should().Be("Vincular contrato");

        var lectura = new TaskCompletionSource<EstadoInvitacionAltaTecDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var iniciada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.LeerInvitacionAsync = id =>
        {
            if (id != ContratoId)
                return fallaEnOtro ? throw new InvalidOperationException() : Task.FromResult<EstadoInvitacionAltaTecDto?>(null);
            iniciada.TrySetResult();
            return lectura.Task;
        };
        var actualizar = cut.Find($"{Invitacion} button").ClickAsync(new MouseEventArgs());
        try
        {
            await iniciada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cut.Render(p => p.Add(c => c.Id, otro));
            cut.FindAll(Invitacion).Should().BeEmpty();
            mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Select(q => q.Id).Should().Equal(ContratoId, ContratoId);
        }
        finally
        {
            lectura.SetResult(new(EstadoInvitacionAltaTecInbound.Fallida, Guid.NewGuid(), false, true, Habilitada: true));
            await actualizar;
        }

        cut.WaitForAssertion(() => cut.Find("[data-pieza=vinculo-contrato]"));
        cut.FindComponent<EditarCondicionesContratoDrawer>().Instance.Contrato.Id.Should().Be(otro);
        if (fallaEnOtro)
        {
            // La excepción deja a la vista cualquier estado que haya escrito la respuesta tardía.
            cut.Find($"{Invitacion} [role=alert]").TextContent.Should().Contain("No se ha podido consultar");
            cut.FindAll($"{Invitacion} [role=status]").Should().BeEmpty();
            cut.FindAll($"{Invitacion} button").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Actualizar la ficha");
        }
        else
            cut.FindAll(Invitacion).Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Select(q => q.ContratoAccesoId)
            .Should().Equal(ContratoId, ContratoId, otro);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_recarga_tras_fallar_el_vinculo_no_sustituye_el_contrato_ni_la_version_de_otra_invitacion(bool duranteLaResolucion)
    {
        var anterior = SinVincular();
        var otro = anterior with { Id = Guid.NewGuid(), Version = Guid.NewGuid() };
        var recargaIniciada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enRecarga = false;
        async Task EsperarRecargaAsync()
        {
            recargaIniciada.TrySetResult();
            await continuar.Task;
        }

        var mediador = Preparar(new MediadorDePrueba
        {
            LeerContratoAsync = async id =>
            {
                if (id != ContratoId) return enRecarga ? throw new InvalidOperationException() : otro;
                if (enRecarga && !duranteLaResolucion) await EsperarRecargaAsync();
                return anterior;
            },
            LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(new(null, null, false, true, Habilitada: true)),
            RespuestaVinculo = Result.Fallo(Error.Crear("X.Interno", "Error de vinculación")),
        });
        async Task<IReadOnlyList<DatosFilaContratoAccesoDto>> LeerDatosAsync(ObtenerDatosDeFilasContratoAccesoQuery consulta)
        {
            if (enRecarga && duranteLaResolucion) await EsperarRecargaAsync();
            return await mediador.Send(consulta);
        }

        var datos = new MediadorPorFuncion(q => LeerDatosAsync((ObtenerDatosDeFilasContratoAccesoQuery)q));
        Services.AddScoped(_ => new ResolutorContratosAcceso(datos));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        await AbrirVincularAsync(cut);
        cut.WaitForAssertion(() => PrincipalDelDialogo(cut).HasAttribute("disabled").Should().BeFalse());
        enRecarga = true;
        var vinculo = PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        try
        {
            // El mediador registra la consulta tras Task.Yield y no hay otro render hasta que se libera la recarga.
            await recargaIniciada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle();
            mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Select(q => q.Id).Should().Equal(ContratoId, ContratoId);
            cut.Render(p => p.Add(c => c.Id, otro.Id));
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            cut.FindAll(Invitacion).Should().BeEmpty();
            mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Select(q => q.Id).Should().Equal(ContratoId, ContratoId);
        }
        finally
        {
            continuar.TrySetResult();
            await vinculo;
        }

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se pudieron cargar los contratos de acceso"));
        // Antes de resolver, la recarga caducada no debe pedir datos. Después, no debe remontar el cajón de A.
        datos.Enviadas.OfType<ObtenerDatosDeFilasContratoAccesoQuery>().Should().HaveCount(duranteLaResolucion ? 2 : 1);
        cut.FindComponents<EditarCondicionesContratoDrawer>().Should().BeEmpty();
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.FindAll(Invitacion).Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerEstadoInvitacionAltaTecQuery>().Should().ContainSingle();

        enRecarga = false;
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find($"{Invitacion} button"));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().OnlyContain(q => q.IncluirActividades);
        await AbrirInvitacionAsync(cut);
        PrincipalDelDialogo(cut).TextContent.Trim().Should().Be(EnviarInvitacion);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        var envio = mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle().Which;
        envio.ContratoAccesoId.Should().Be(otro.Id);
        envio.Version.Should().Be(otro.Version);
    }

    [Fact]
    public async Task Tras_un_fallo_seguro_el_reintento_exige_otra_confirmacion_y_la_version_releida()
    {
        var version = Guid.NewGuid();
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.InvitarAsync = _ => Task.FromResult(Result.Fallo(Error.Crear("Email.NoConfigurado", "interno")));
        var cut = DetalleSinVincular(mediador);
        await AbrirInvitacionAsync(cut);
        mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(
            new(EstadoInvitacionAltaTecInbound.Fallida, version, false, true, Habilitada: true));
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.Find($"{Invitacion} button").TextContent.Trim().Should().Be(ReintentarInvitacion);
        await AbrirInvitacionAsync(cut);
        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle();
        mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(null);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Select(c => c.VersionInvitacionParaReintento)
            .Should().Equal((Guid?)null, version);
        cut.Find($"{Invitacion} [role=alert]").TextContent.Should().Contain("no está disponible");
        cut.FindAll($"{Invitacion} [role=status]").Should().BeEmpty();
        cut.FindAll($"{Invitacion} button").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_doble_clic_envia_una_sola_vez_y_la_respuesta_tardia_no_cierra_el_dialogo_de_la_nueva_visita(bool volver)
    {
        var enCurso = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enviado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otro = Guid.NewGuid();
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.Contratos = [SinVincular(), Contrato(id: otro, vinculado: false)];
        mediador.InvitarAsync = _ =>
        {
            enviado.TrySetResult();
            return enCurso.Task;
        };
        var cut = DetalleSinVincular(mediador);
        await AbrirInvitacionAsync(cut);
        var primero = PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        await enviado.Task.WaitAsync(TimeSpan.FromSeconds(5));
        PrincipalDelDialogo(cut).HasAttribute("disabled").Should().BeTrue();
        var segundo = PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.Render(p => p.Add(c => c.Id, otro));
        cut.WaitForAssertion(() => cut.Find($"{Invitacion} button").TextContent.Trim().Should().Be(EnviarInvitacion));
        if (volver)
        {
            cut.Render(p => p.Add(c => c.Id, ContratoId));
            cut.WaitForAssertion(() => cut.Find($"{Invitacion} button").TextContent.Trim().Should().Be(EnviarInvitacion));
        }
        cut.FindComponent<EditarCondicionesContratoDrawer>().Instance.Contrato.Id.Should().Be(volver ? ContratoId : otro);
        await AbrirInvitacionAsync(cut);
        enCurso.SetResult(Result.Fallo(Error.Crear("InvitacionAltaTec.ResultadoIncierto", "interno")));
        await Task.WhenAll(primero, segundo);

        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle().Which.ContratoAccesoId.Should().Be(ContratoId);
        PrincipalDelDialogo(cut).TextContent.Trim().Should().Be(EnviarInvitacion);
        PrincipalDelDialogo(cut).HasAttribute("disabled").Should().BeFalse();
        cut.Find(Invitacion).TextContent.Should().NotContain("No podemos confirmar");
    }
}
