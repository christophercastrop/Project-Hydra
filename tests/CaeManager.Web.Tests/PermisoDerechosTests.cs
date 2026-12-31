using Bunit;
using CaeManager.Application.CapacidadesTenant;
using CaeManager.Application.CapacidadesTenant.Commands.ConcederCapacidadTenant;
using CaeManager.Application.CapacidadesTenant.Commands.RevocarCapacidadTenant;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Queries.ObtenerCuentaUsuario;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Features.Usuarios.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

public class PermisoDerechosTests : BunitContext
{
    private readonly UsuarioListaDto _cuenta = new(Guid.NewGuid(), "ana@example.org", "Ana", "GestorCae",
        true, false, false, new AlcanceUsuarioDto("", false, ""), Version: Guid.NewGuid());
    private readonly MediadorPorFuncion _mediador;
    private PermisoDerechosDto? _estado;
    private string _rol = "GestorCae";

    public PermisoDerechosTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        _mediador = new MediadorPorFuncion(request => request switch
        {
            ObtenerCuentaUsuarioQuery { IncluirPermisoDerechos: true } => Result.Exito(new CuentaUsuario(
                _cuenta.Id, _cuenta.Email, _cuenta.NombreCompleto, true, [_rol], false, true, false,
                _cuenta.Version)
            { PermisoDerechos = _estado }),
            ConcederCapacidadTenantCommand or RevocarCapacidadTenantCommand => Result.Exito(),
            _ => throw new NotSupportedException()
        });
        Services.AddScoped<IMediator>(_ => _mediador);
    }

    [Theory]
    [InlineData(true, "Revocar permiso")]
    [InlineData(false, "Conceder permiso")]
    public async Task Solo_confirma_la_accion_vista_y_recarga_la_concesion(bool vigente, string accion)
    {
        var id = Guid.NewGuid();
        _estado = new(vigente ? id : null, !vigente);
        var cut = Render<PermisoDerechos>(p => p.Add(c => c.Cuenta, _cuenta));
        cut.Markup.Should().Contain(_cuenta.Email);
        var consulta = new ObtenerCuentaUsuarioQuery(_cuenta.Id) { IncluirPermisoDerechos = true };
        _mediador.Enviadas.Should().Equal(consulta);
        _estado = new(vigente ? null : id, vigente);
        await cut.FindAll("button").Single(b => b.TextContent.Contains(accion)).ClickAsync(new MouseEventArgs());

        object orden = vigente
            ? new RevocarCapacidadTenantCommand(_cuenta.Id, CapacidadTenant.DerechosDelInteresado, id)
            : new ConcederCapacidadTenantCommand(_cuenta.Id, CapacidadTenant.DerechosDelInteresado);
        _mediador.Enviadas.Should().Equal(consulta, orden, consulta);
        cut.Find("[role=status]").TextContent.Should().Contain("guardado");
        cut.Find("[role=dialog]").TextContent.Should().Contain(vigente ? "no tiene una concesión" : "Esta cuenta tiene una concesión vigente");
    }

    [Fact]
    public void El_acceso_por_rol_se_distingue_de_la_concesion_explicita()
    {
        _rol = "Administrador";
        _estado = new(null, true);
        var cut = Render<PermisoDerechos>(p => p.Add(c => c.Cuenta, _cuenta));
        cut.Find("[role=dialog]").TextContent.Should().Contain("Acceso por el rol").And.Contain("no tiene una concesión");
        cut.Markup.Should().NotContain("Revocar permiso");
    }

    [Fact]
    public void La_denegacion_no_ofrece_ninguna_escritura()
    {
        var cut = Render<PermisoDerechos>(p => p.Add(c => c.Cuenta, _cuenta));
        cut.Find("[role=alert]").TextContent.Should().Contain("confirmar");
        cut.Markup.Should().NotContain("Revocar permiso").And.NotContain("Conceder permiso");
    }
}
