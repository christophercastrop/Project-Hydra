using System.Globalization;
using Bunit;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Plataforma.Commands.ConcederPrivilegio;
using CaeManager.Application.Plataforma.Commands.RevocarConcesionPrivilegio;
using CaeManager.Application.Plataforma.Queries.ObtenerGestionAprovisionamiento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plataforma.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class ConcederAprovisionamientoTests : BunitContext
{
    private readonly CuentaBeneficiariaDto _cuenta = new(Guid.NewGuid(), "Eva");
    private readonly OrganizacionObjetivo _objetivo = new() { Id = Guid.NewGuid(), Nombre = "Delta" };
    private readonly MediadorPorFuncion _mediador;
    private GestionAprovisionamientoDto? _datos;
    private Task<GestionAprovisionamientoDto?>? _revalidacion;
    private readonly TaskCompletionSource<Result<Guid>> _alta = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Result> _baja = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcederAprovisionamientoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        _datos = new(new([_cuenta], [_objetivo]), []);
        _mediador = new MediadorPorFuncion(p => p switch
        {
            ObtenerGestionAprovisionamientoQuery when _revalidacion is not null => _revalidacion,
            ObtenerGestionAprovisionamientoQuery => _datos,
            ConcederPrivilegioCommand => _alta.Task,
            RevocarConcesionPrivilegioCommand => _baja.Task,
            _ => throw new InvalidOperationException()
        });
        Services.AddSingleton<IMediator>(_mediador);
    }

    private const string EnlaceApertura = "a[href='/plataforma/abrir-aprovisionamiento']";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_se_cierra_la_pagina_o_cambia_el_acto_durante_la_revalidacion_no_revoca(bool cerrar)
    {
        const string ruta = "/plataforma/conceder-aprovisionamiento?acto=";
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo(ruta + "administrador");
        var fila = new AprovisionamientoRevocableDto(Guid.NewGuid(), _cuenta.Id, true, "Delta",
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        _datos = new(null, [fila]);
        var pagina = Render<ConcederAprovisionamiento>();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        var espera = new TaskCompletionSource<GestionAprovisionamientoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _revalidacion = espera.Task;
        _baja.SetResult(Result.Exito());
        var envio = pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerGestionAprovisionamientoQuery>().Should().HaveCount(2));

        if (cerrar)
            await DisposeComponentsAsync();
        else
        {
            await pagina.InvokeAsync(() => navegacion.NavigateTo(ruta + "revocacion"));
            pagina.WaitForAssertion(() => pagina.FindAll("button").Should().BeEmpty());
            await pagina.InvokeAsync(() => navegacion.NavigateTo(ruta + "administrador"));
        }

        espera.SetResult(_datos);
        await envio.WaitAsync(TimeSpan.FromSeconds(10));
        _mediador.Enviadas.OfType<RevocarConcesionPrivilegioCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("administrador", CapacidadPrivilegio.ConcesionAdministrador)]
    [InlineData("revocacion", CapacidadPrivilegio.RevocacionOperadorCaeExterno)]
    public async Task La_concesion_para_Soporte_TALVEG_identifica_cuenta_y_organizacion_y_solo_concede_el_acto_revisado(
        string acto, CapacidadPrivilegio capacidad)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/plataforma/conceder-aprovisionamiento?acto={acto}");
        var pagina = Render<ConcederAprovisionamiento>();
        await pagina.FindAll("select")[0].ChangeAsync(new ChangeEventArgs { Value = _cuenta.Id.ToString() });
        await pagina.FindAll("select")[1].ChangeAsync(new ChangeEventArgs { Value = _objetivo.Id.ToString() });
        await EscribirAsync(pagina, "dias", "1");
        await EscribirAsync(pagina, "motivo", "SOP-0042");
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.Markup.Should().Contain(_cuenta.Id.ToString()).And.Contain(_objetivo.Id.ToString());
        _mediador.Enviadas.OfType<ConcederPrivilegioCommand>().Should().BeEmpty();
        _alta.SetResult(Result.Exito(Guid.NewGuid()));
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        _mediador.Enviadas.OfType<ConcederPrivilegioCommand>().Should().Equal(
            new ConcederPrivilegioCommand(_cuenta.Id, _objetivo.Id, 1, "SOP-0042", capacidad));
        _mediador.Enviadas.OfType<ObtenerGestionAprovisionamientoQuery>().Should().OnlyContain(q => q.Capacidad == capacidad);
    }

    [Theory]
    [InlineData("es-ES", "Abrir una Sesión Privilegiada de Aprovisionamiento", "con la cuenta beneficiaria")]
    [InlineData("ca-ES", "Obrir una Sessió Privilegiada d’Aprovisionament", "amb el compte beneficiari")]
    public void Solo_enlaza_para_la_cuenta_beneficiaria_de_una_concesion_vigente(
        string idioma, string enlace, string indicacion)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var ahora = DateTime.UtcNow;
            var ajena = new AprovisionamientoRevocableDto(Guid.NewGuid(), _cuenta.Id, false, null,
                ahora.AddDays(-2), ahora.AddDays(1));
            var vencida = ajena with { ConcesionId = Guid.NewGuid(), EsPropia = true, HastaUtc = ahora.AddDays(-1) };
            _datos = new(null, [ajena, vencida]);

            var concedente = Render<ConcederAprovisionamiento>();
            concedente.FindAll(EnlaceApertura).Should().BeEmpty();
            concedente.FindAll("p").Should().Contain(p => p.TextContent.Contains(indicacion));

            _datos = new(null, [ajena, vencida with { HastaUtc = ahora.AddHours(1) }]);
            var beneficiaria = Render<ConcederAprovisionamiento>();
            beneficiaria.FindAll(EnlaceApertura).Should().ContainSingle().Which.TextContent.Should().Be(enlace);
            beneficiaria.FindAll("p").Should().NotContain(p => p.TextContent.Contains(indicacion));
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public void Sin_contexto_no_ofrece_ninguna_accion()
    {
        _datos = null;
        var pagina = Render<ConcederAprovisionamiento>();
        pagina.FindAll("select, input, button").Should().BeEmpty();
        pagina.FindAll(EnlaceApertura).Should().BeEmpty();
        pagina.Find("[role=status]").TextContent.Should().Contain("verificación en dos pasos");
    }

    [Fact]
    public async Task Exige_seleccion_explicita_motivo_y_vigencia_y_confirma_una_sola_concesion_acotada()
    {
        var pagina = Render<ConcederAprovisionamiento>();
        bool Bloqueado() => pagina.Find("button").HasAttribute("disabled");
        Bloqueado().Should().BeTrue();
        pagina.Find("input[name=dias]").GetAttribute("value").Should().BeNullOrEmpty();
        await EscribirAsync(pagina, "dias", "90");
        await EscribirAsync(pagina, "motivo", "Alta");
        Bloqueado().Should().BeTrue();
        await pagina.FindAll("select")[0].ChangeAsync(new ChangeEventArgs { Value = _cuenta.Id.ToString() });
        Bloqueado().Should().BeTrue();
        await pagina.FindAll("select")[1].ChangeAsync(new ChangeEventArgs { Value = _objetivo.Id.ToString() });
        Bloqueado().Should().BeFalse();
        await EscribirAsync(pagina, "motivo", "  ");
        Bloqueado().Should().BeTrue();
        await EscribirAsync(pagina, "motivo", "Alta");
        await EscribirAsync(pagina, "dias", "91");
        Bloqueado().Should().BeTrue();
        await EscribirAsync(pagina, "dias", "2");

        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.FindAll("dd").Select(d => d.TextContent).Should().Equal("Eva", "Delta", "2", "Alta");
        _mediador.Enviadas.OfType<ConcederPrivilegioCommand>().Should().BeEmpty();
        var confirmar = pagina.Find("button");
        var envio = confirmar.ClickAsync(new MouseEventArgs());
        var segundo = confirmar.ClickAsync(new MouseEventArgs());
        pagina.WaitForAssertion(() => Bloqueado().Should().BeTrue());
        var id = Guid.NewGuid();
        _alta.SetResult(Result.Exito(id));
        await Task.WhenAll(envio, segundo).WaitAsync(TimeSpan.FromSeconds(10));

        _mediador.Enviadas.OfType<ConcederPrivilegioCommand>().Should().Equal(
            new ConcederPrivilegioCommand(_cuenta.Id, _objetivo.Id, 2, "Alta", CapacidadPrivilegio.Aprovisionamiento));
        pagina.Find("[role=status]").TextContent.Should().Contain(id.ToString());
        Bloqueado().Should().BeTrue();
    }

    [Theory]
    [InlineData("es-ES", "Cuenta no disponible")]
    [InlineData("ca-ES", "Compte no disponible")]
    public void Muestra_el_nombre_fuera_del_selector_y_si_falta_no_muestra_el_identificador(string idioma, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var fila = new AprovisionamientoRevocableDto(Guid.NewGuid(), _cuenta.Id, false, null,
                DateTime.UtcNow.AddDays(-1), null, _cuenta.Nombre);
            var ilegible = fila with { ConcesionId = Guid.NewGuid(), BeneficiarioId = Guid.NewGuid(), NombreBeneficiario = null };
            _datos = new(new([], [_objetivo]), [fila, ilegible]);

            var pagina = Render<ConcederAprovisionamiento>();

            var filas = pagina.FindAll("p").Select(p => p.TextContent).ToArray();
            filas.Single(t => t.Contains(fila.ConcesionId.ToString())).Should().Contain(_cuenta.Nombre);
            filas.Single(t => t.Contains(ilegible.ConcesionId.ToString())).Should().Contain(aviso)
                .And.NotContain(ilegible.BeneficiarioId.ToString());
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData("es-ES", "Desde el", "Hasta el")]
    [InlineData("ca-ES", "Des del dia", "Fins al dia")]
    public void Distingue_las_concesiones_propias_por_organizacion_y_muestra_la_vigencia_en_hora_peninsular(
        string idioma, string desde, string hasta)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var inicio = new DateTime(2026, 12, 10, 23, 30, 0, DateTimeKind.Utc);
            var fin = inicio.AddDays(1);
            var delta = new AprovisionamientoRevocableDto(Guid.NewGuid(), _cuenta.Id, true, "Delta", inicio, fin);
            var norte = delta with { ConcesionId = Guid.NewGuid(), Organizaciones = "Norte" };
            _datos = new(null, [delta, norte]);

            var pagina = Render<ConcederAprovisionamiento>();

            var vigencia = $"{desde} {inicio.AddHours(1):g} · {hasta} {fin.AddHours(1):g} ·";
            var filas = pagina.FindAll("p").Select(p => p.TextContent).ToArray();
            filas.Single(t => t.Contains(delta.ConcesionId.ToString())).Should().Contain($"Delta · {vigencia}");
            filas.Single(t => t.Contains(norte.ConcesionId.ToString())).Should().Contain($"Norte · {vigencia}");
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Sin_autoridad_global_permite_cancelar_y_confirmar_una_sola_revocacion_aunque_cambie_el_nombre()
    {
        var id = Guid.NewGuid();
        var fila = new AprovisionamientoRevocableDto(id, _cuenta.Id, true, "Delta",
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        _datos = new(null, [fila]);
        var pagina = Render<ConcederAprovisionamiento>();
        pagina.FindAll("select").Should().BeEmpty();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.Markup.Should().Contain(id.ToString());
        pagina.Find("button").TextContent.Should().Contain("Confirmar revocación");
        await pagina.FindAll("button")[1].ClickAsync(new MouseEventArgs());
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        _mediador.Enviadas.OfType<RevocarConcesionPrivilegioCommand>().Should().BeEmpty();

        _datos = new(null, [fila with { Organizaciones = "Delta Norte" }]);
        var confirmar = pagina.Find("button");
        var envio = confirmar.ClickAsync(new MouseEventArgs());
        var segundo = confirmar.ClickAsync(new MouseEventArgs());
        pagina.WaitForAssertion(() => pagina.Find("button").HasAttribute("disabled").Should().BeTrue());
        _datos = new(null, []);
        _baja.SetResult(Result.Exito());
        await Task.WhenAll(envio, segundo).WaitAsync(TimeSpan.FromSeconds(10));

        _mediador.Enviadas.OfType<RevocarConcesionPrivilegioCommand>().Should().Equal(new RevocarConcesionPrivilegioCommand(id));
        pagina.FindAll("button").Should().BeEmpty();
        pagina.Markup.Should().NotContain(id.ToString());
    }

    [Fact]
    public async Task Si_desaparece_la_concesion_antes_de_confirmar_no_revoca_aunque_quede_otra()
    {
        var fila = new AprovisionamientoRevocableDto(Guid.NewGuid(), _cuenta.Id, false, null, DateTime.UtcNow.AddDays(-1), null);
        _datos = new(null, [fila]);
        var pagina = Render<ConcederAprovisionamiento>();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());

        _datos = new(null, [fila with { ConcesionId = Guid.NewGuid() }]);
        _baja.SetResult(Result.Exito());
        await pagina.Find("button").ClickAsync(new MouseEventArgs());

        _mediador.Enviadas.OfType<RevocarConcesionPrivilegioCommand>().Should().BeEmpty();
        pagina.Find("[role=alert]").TextContent.Should().Contain("permisos");
        pagina.Markup.Should().NotContain(fila.ConcesionId.ToString());
    }

    [Fact]
    public async Task Si_falla_la_respuesta_tras_guardar_la_revocacion_reintentar_solo_actualiza_la_lista()
    {
        var id = Guid.NewGuid();
        _datos = new(null, [new(id, _cuenta.Id, false, null, DateTime.UtcNow.AddDays(-1), null)]);
        var pagina = Render<ConcederAprovisionamiento>();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        var envio = pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.WaitForAssertion(() => _mediador.Enviadas.OfType<RevocarConcesionPrivilegioCommand>().Should().ContainSingle());

        _datos = new(null, []);
        _baja.SetException(new InvalidOperationException("La revocación se guardó, pero se perdió la respuesta."));
        await envio.WaitAsync(TimeSpan.FromSeconds(10));

        pagina.Find("[role=alert]").TextContent.Should()
            .Contain("Actualiza la lista y comprueba el resultado antes de repetir la operación.");
        var reintentar = pagina.FindAll("button").Should().ContainSingle().Which;
        reintentar.TextContent.Should().Contain("Reintentar");
        await reintentar.ClickAsync(new MouseEventArgs());

        pagina.FindAll("[role=alert], button").Should().BeEmpty();
        pagina.Markup.Should().Contain("No hay concesiones que puedas revocar.");
        _mediador.Enviadas.OfType<RevocarConcesionPrivilegioCommand>().Should().Equal(new RevocarConcesionPrivilegioCommand(id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_cuenta_deja_de_ser_apta_se_retira_del_selector_y_no_se_confirma_el_alta(bool alRevalidar)
    {
        var pagina = Render<ConcederAprovisionamiento>();
        pagina.Markup.Should().Contain("ya activada y con permisos de escritura");
        await pagina.FindAll("select")[0].ChangeAsync(new ChangeEventArgs { Value = _cuenta.Id.ToString() });
        await pagina.FindAll("select")[1].ChangeAsync(new ChangeEventArgs { Value = _objetivo.Id.ToString() });
        await EscribirAsync(pagina, "dias", "1");
        await EscribirAsync(pagina, "motivo", "Alta");
        await pagina.Find("button").ClickAsync(new MouseEventArgs());

        var sinBeneficiaria = new GestionAprovisionamientoDto(new([], [_objetivo]), []);
        if (alRevalidar)
            _datos = sinBeneficiaria;
        var envio = pagina.Find("button").ClickAsync(new MouseEventArgs());
        if (!alRevalidar)
        {
            pagina.WaitForAssertion(() => _mediador.Enviadas.OfType<ConcederPrivilegioCommand>().Should().ContainSingle());
            _datos = sinBeneficiaria;
        }
        _alta.SetResult(Result.Fallo<Guid>(Error.Crear("ConcesionPrivilegio.CuentaNoApta", "Detalle interno")));
        await envio.WaitAsync(TimeSpan.FromSeconds(10));

        _mediador.Enviadas.OfType<ConcederPrivilegioCommand>().Should().HaveCount(alRevalidar ? 0 : 1);
        pagina.Find("[role=alert]").TextContent.Should().Contain("activación").And.Contain("permisos de escritura")
            .And.NotContain("Detalle interno");
        pagina.FindAll("select")[0].TextContent.Should().NotContain(_cuenta.Nombre);
        pagina.FindAll("select")[1].TextContent.Should().Contain(_objetivo.Nombre);
    }

    [Fact]
    public void Un_acto_desconocido_no_consulta_cuentas_ni_organizaciones()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/plataforma/conceder-aprovisionamiento?acto=desconocido");
        var pagina = Render<ConcederAprovisionamiento>();

        _mediador.Enviadas.Should().BeEmpty();
        pagina.FindAll("select").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_cambio_de_nombre_con_los_mismos_identificadores_invalida_la_confirmacion(bool cambiaCuenta)
    {
        var pagina = Render<ConcederAprovisionamiento>();
        await pagina.FindAll("select")[0].ChangeAsync(new ChangeEventArgs { Value = _cuenta.Id.ToString() });
        await pagina.FindAll("select")[1].ChangeAsync(new ChangeEventArgs { Value = _objetivo.Id.ToString() });
        await EscribirAsync(pagina, "dias", "1");
        await EscribirAsync(pagina, "motivo", "Alta");
        await pagina.Find("button").ClickAsync(new MouseEventArgs());

        var cuenta = cambiaCuenta ? new CuentaBeneficiariaDto(_cuenta.Id, "Otra cuenta") : _cuenta;
        var objetivo = cambiaCuenta ? _objetivo : new OrganizacionObjetivo { Id = _objetivo.Id, Nombre = "Otra organización" };
        _datos = new(new([cuenta], [objetivo]), []);
        _alta.SetResult(Result.Exito(Guid.NewGuid()));
        await pagina.Find("button").ClickAsync(new MouseEventArgs());

        pagina.Find("[role=alert]").TextContent.Should().Contain("permisos");
        pagina.FindAll("select")[0].TextContent.Should().Contain(cuenta.Nombre);
        pagina.FindAll("select")[1].TextContent.Should().Contain(objetivo.Nombre);
        _mediador.Enviadas.OfType<ConcederPrivilegioCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_se_pierde_la_autoridad_antes_de_confirmar_no_envia_el_comando()
    {
        var pagina = Render<ConcederAprovisionamiento>();
        await pagina.FindAll("select")[0].ChangeAsync(new ChangeEventArgs { Value = _cuenta.Id.ToString() });
        await pagina.FindAll("select")[1].ChangeAsync(new ChangeEventArgs { Value = _objetivo.Id.ToString() });
        await EscribirAsync(pagina, "dias", "1");
        await EscribirAsync(pagina, "motivo", "Alta");
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        _datos = new(null, []);
        await pagina.Find("button").ClickAsync(new MouseEventArgs());

        _mediador.Enviadas.OfType<ConcederPrivilegioCommand>().Should().BeEmpty();
        pagina.Find("[role=alert]").TextContent.Should().Contain("permisos");
        pagina.Markup.Should().NotContain(_cuenta.Nombre).And.NotContain(_objetivo.Nombre);
        pagina.FindAll("select").Should().BeEmpty();
    }

    private static async Task EscribirAsync(IRenderedComponent<ConcederAprovisionamiento> pagina, string nombre, string valor)
    {
        var campo = pagina.Find($"input[name={nombre}]");
        await campo.InputAsync(new ChangeEventArgs { Value = valor });
        await campo.BlurAsync(new FocusEventArgs());
    }
}
