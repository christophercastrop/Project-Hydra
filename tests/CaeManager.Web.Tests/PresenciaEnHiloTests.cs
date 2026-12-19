using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Presencia;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Features.Comunicaciones.Components;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

public class PresenciaEnHiloTests : BunitContext
{
    private readonly PresenciaEnConversaciones _presencia = new(NullLogger<PresenciaEnConversaciones>.Instance);
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _conversacion = Guid.NewGuid();

    public PresenciaEnHiloTests()
    {
        var tenantActual = new TenantFijo(_tenant);
        Services.AddLocalization();
        Services.AddSingleton<IPresenciaEnConversaciones>(_presencia);
        Services.AddSingleton<ITenantActual>(tenantActual);
        Services.AddSingleton<ICurrentUserService>(new UsuarioFijo(_usuario));
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        // Sin base de datos, la lectura del nombre falla: la pantalla avisa igual, sin nombre.
        Services.AddSingleton(new DirectorioUsuariosTenant(null!, null!, tenantActual, new PuertaAccesoDatos(),
            new CaeManagerDbContext(new DbContextOptionsBuilder<CaeManagerDbContext>().Options,
                DataProtectionProvider.Create(nameof(PresenciaEnHiloTests)), tenantActual), null!));
    }

    private IRenderedComponent<PresenciaEnHilo> Pintar(bool escribiendo = false) =>
        Render<PresenciaEnHilo>(p => p.Add(x => x.ConversacionId, _conversacion).Add(x => x.Escribiendo, escribiendo));

    [Fact]
    public void Avisa_de_quien_entra_escribe_y_se_va()
    {
        var cut = Pintar();
        cut.FindAll("p").Should().BeEmpty("quien mira no se avisa a sí mismo");

        var otra = _presencia.Entrar(_tenant, _conversacion, Guid.NewGuid(), () => { });
        cut.WaitForAssertion(() => cut.Find("[role=status] p").TextContent.Should().Be("Otra persona también tiene abierta esta conversación."));

        otra.Escribiendo(true);
        cut.WaitForAssertion(() => cut.Find("[role=status] p").TextContent.Should().Be("Otra persona tiene una respuesta a medias en esta conversación."));

        otra.Dispose();
        cut.WaitForAssertion(() => cut.FindAll("p").Should().BeEmpty());
    }

    [Fact]
    public void El_aviso_sale_en_el_idioma_de_quien_mira_y_no_en_el_de_quien_entra()
    {
        var cut = Pintar();

        var propio = System.Globalization.CultureInfo.CurrentUICulture;
        IEntradaEnConversacion otra;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new("ca-ES");
            otra = _presencia.Entrar(_tenant, _conversacion, Guid.NewGuid(), () => { });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = propio;
        }

        using (otra)
            cut.WaitForAssertion(() => cut.Find("[role=status] p").TextContent.Should().Be("Otra persona también tiene abierta esta conversación."));
    }

    [Fact]
    public void Dice_a_las_demas_que_se_escribe_y_al_cambiar_de_hilo_deja_el_anterior()
    {
        using var otra = _presencia.Entrar(_tenant, _conversacion, Guid.NewGuid(), () => { });
        var cut = Pintar();
        cut.WaitForAssertion(() => otra.Otras().Should().Equal(new PersonaEnConversacion(_usuario, false)));

        cut.Render(p => p.Add(x => x.Escribiendo, true));
        otra.Otras().Should().Equal(new PersonaEnConversacion(_usuario, true));

        cut.Render(p => p.Add(x => x.ConversacionId, Guid.NewGuid()));
        otra.Otras().Should().BeEmpty();
        cut.FindAll("p").Should().BeEmpty();
    }

    [Fact]
    public void Ni_otro_Tenant_ni_otra_conversacion_se_cruzan_y_varias_pestanas_son_una_persona()
    {
        var persona = Guid.NewGuid();
        using var mira = _presencia.Entrar(_tenant, _conversacion, _usuario, () => { });
        using var otroTenant = _presencia.Entrar(Guid.NewGuid(), _conversacion, persona, () => { });
        using var otroHilo = _presencia.Entrar(_tenant, Guid.NewGuid(), persona, () => { });
        mira.Otras().Should().BeEmpty();

        using var pestanaUno = _presencia.Entrar(_tenant, _conversacion, persona, () => { });
        using var pestanaDos = _presencia.Entrar(_tenant, _conversacion, persona, () => { });
        pestanaDos.Escribiendo(true);
        mira.Otras().Should().Equal(new PersonaEnConversacion(persona, true));
    }

    [Fact]
    public void Una_pantalla_muerta_no_impide_avisar_a_las_demas()
    {
        var avisos = 0;
        using var muerta = _presencia.Entrar(_tenant, _conversacion, Guid.NewGuid(), () => throw new InvalidOperationException("circuito muerto"));
        using var viva = _presencia.Entrar(_tenant, _conversacion, Guid.NewGuid(), () => avisos++);

        using var nueva = _presencia.Entrar(_tenant, _conversacion, Guid.NewGuid(), () => { });

        avisos.Should().Be(1);
    }

    private sealed class TenantFijo(Guid id) : ITenantActual
    {
        public Guid? TenantId => id;
    }
}