using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento.Subencargados;
using CaeManager.Domain.Common;
using CaeManager.Domain.Cumplimiento.Subencargados;
using CaeManager.Web.Features.Cumplimiento;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

public class PanelSubencargadosTests : BunitContext
{
    private readonly Registro _registro = new();

    public PanelSubencargadosTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ICatalogoSubencargados>(_ => _registro);
        Services.AddScoped<IMediator>(_ => _registro);
    }

    private IRenderedComponent<PanelSubencargados> Abrir(bool plataforma)
    {
        Guid? tenant = plataforma ? null : _registro.Fila.TenantPropietarioId;
        var cut = Render<PanelSubencargados>(p => p.Add(c => c.Plataforma, plataforma)
            .Add(c => c.TenantPropietarioVistoId, tenant));
        _registro.Enviados.Should().BeEmpty();
        cut.Find("button").Click();
        _registro.Enviados.Should().ContainSingle().Which.Should().Be((plataforma, tenant));
        return cut;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_lectura_denegada_no_muestra_acciones(bool plataforma)
    {
        _registro.Denegar = true;
        var cut = Abrir(plataforma);
        cut.Find("[role=alert]").TextContent.Should().NotBeNullOrWhiteSpace();
        cut.FindAll("button").Should().ContainSingle();
        cut.Markup.Should().NotContain(_registro.Fila.Nombre);
    }

    [Fact]
    public void La_organizacion_solo_objeta_para_su_Tenant_con_motivo_y_confirmacion()
    {
        var fila = _registro.Fila;
        var cut = Abrir(false);
        cut.FindAll("button").Should().HaveCount(2);
        cut.FindAll("button").Single(b => b.TextContent.Contains("Registrar objeción")).Click();
        cut.FindAll("button").Last().HasAttribute("disabled").Should().BeTrue();
        cut.Find("textarea").Input("  No deseamos este uso  ");
        _registro.Enviados.OfType<ICommandBase>().Should().BeEmpty();
        cut.FindAll("button").Last().Click();

        _registro.Enviados.OfType<ObjetarSubencargadoCommand>().Should().Equal(
            new ObjetarSubencargadoCommand(fila.Id, "No deseamos este uso", fila.TenantPropietarioId!.Value));
        cut.Find("[role=status]").TextContent.Should().Contain("Objeción registrada");
        cut.FindAll("button").Should().ContainSingle();
        cut.FindAll("p").Should().Contain(p => p.TextContent.Contains("ya registró"));
    }

    [Theory]
    [InlineData("Ia", true)]
    [InlineData("Resolucion", false)]
    public async Task Proponer_exige_elegir_el_efecto_y_no_envia_avisos(string opcion, bool admiteExclusion)
    {
        var cut = Abrir(true);
        cut.FindAll("button").Single(b => b.TextContent.Contains("Proponer")).Click();
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "Proveedor" });
        cut.FindAll("textarea")[0].Input("Clasificación");
        cut.FindAll("textarea")[1].Input("UE");
        cut.FindAll("button").Last().HasAttribute("disabled").Should().BeTrue();
        cut.Find("select").Change(opcion);
        cut.FindAll("button").Last().Click();
        _registro.Enviados.OfType<ICommandBase>().Should().ContainSingle().Which.Should().Be(
            new ProponerSubencargadoCommand("Proveedor", "Clasificación", "UE", admiteExclusion,
                admiteExclusion ? ConmutadorExclusionSubencargado.Ia : null));
    }

    [Theory]
    [InlineData("Enviar avisos")]
    [InlineData("Activar subencargado")]
    [InlineData("Retirar subencargado")]
    public void Plataforma_confirma_el_destino_y_recarga_tras_la_orden(string accion)
    {
        var fila = _registro.Fila;
        var cut = Abrir(true);
        cut.Markup.Should().NotContain("Registrar objeción");
        cut.FindAll("button").Single(b => b.TextContent.Contains(accion)).Click();
        cut.Markup.Should().Contain(fila.Id.ToString());
        if (accion.StartsWith("Retirar", StringComparison.Ordinal))
        {
            cut.FindAll("button").Last().HasAttribute("disabled").Should().BeTrue();
            cut.Find("textarea").Input(" Fin ");
        }
        _registro.Enviados.OfType<ICommandBase>().Should().BeEmpty();
        cut.FindAll("button").Last().Click();
        ICommandBase esperado = accion switch
        {
            "Enviar avisos" => new AvisarCambioSubencargadoCommand(fila.Id),
            "Activar subencargado" => new ActivarSubencargadoCommand(fila.Id),
            _ => new RetirarSubencargadoCommand(fila.Id, "Fin", fila.Version)
        };
        _registro.Enviados.OfType<ICommandBase>().Should().ContainSingle().Which.Should().Be(esperado);
        _registro.Enviados.Last().Should().Be((true, (Guid?)null));
        if (accion == "Enviar avisos")
            cut.Find("[role=status]").TextContent.Should().Contain("Sin confirmar 3").And.Contain("Sin destinatario 4");
    }

    [Theory]
    [InlineData(EstadoSubencargado.Propuesto, true, false, true)]
    [InlineData(EstadoSubencargado.Avisado, true, true, true)]
    [InlineData(EstadoSubencargado.Activo, false, false, true)]
    [InlineData(EstadoSubencargado.Retirado, false, false, false)]
    public void La_ficha_ofrece_solo_las_operaciones_del_estado(
        EstadoSubencargado estado, bool avisar, bool activar, bool retirar)
    {
        _registro.Fila = _registro.Fila with { Estado = estado };
        var cut = Abrir(true);
        var botones = cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();
        botones.Contains("Enviar avisos").Should().Be(avisar);
        botones.Contains("Activar subencargado").Should().Be(activar);
        botones.Contains("Retirar subencargado").Should().Be(retirar);
    }

    [Fact]
    public void Cancelar_una_retirada_descarta_el_motivo_y_no_escribe()
    {
        var cut = Abrir(true);
        cut.FindAll("button").Single(b => b.TextContent.Contains("Retirar subencargado")).Click();
        cut.Find("textarea").Input("Fin");
        cut.FindAll("button").Single(b => b.TextContent.Contains("Cancelar")).Click();
        cut.FindAll("button").Single(b => b.TextContent.Contains("Retirar subencargado")).Click();
        cut.FindAll("button").Last().HasAttribute("disabled").Should().BeTrue();
        _registro.Enviados.OfType<ICommandBase>().Should().BeEmpty();
    }

    [Fact]
    public void Si_se_interrumpe_el_lote_se_indica_junto_al_balance_parcial()
    {
        _registro.Interrumpido = true;
        var cut = Abrir(true);
        cut.FindAll("button").Single(b => b.TextContent.Contains("Enviar avisos")).Click();
        cut.FindAll("button").Last().Click();
        cut.Find("[role=status]").TextContent.Should().Contain("interrumpido").And.Contain("avisadas ahora 1");
    }

    [Fact]
    public void Un_fallo_tras_el_aviso_no_repite_el_envio_ni_deja_la_confirmacion_abierta()
    {
        _registro.PerderRespuesta = true;
        var cut = Abrir(true);
        cut.FindAll("button").Single(b => b.TextContent.Contains("Enviar avisos")).Click();
        cut.FindAll("button").Last().Click();
        cut.Find("[role=alert]").TextContent.Should().Contain("antes de repetir");
        cut.FindAll("button").Should().ContainSingle();
        _registro.Enviados.OfType<AvisarCambioSubencargadoCommand>().Should().ContainSingle();
    }

    internal sealed class Registro : IMediator, ICatalogoSubencargados
    {
        public List<object> Enviados { get; } = [];
        public bool Denegar { get; set; }
        public bool Interrumpido { get; set; }
        public bool PerderRespuesta { get; set; }
        public SubencargadoDto Fila { get; set; } = new(Guid.NewGuid(), "Empresa de prueba", "Servicio", "UE",
            false, EstadoSubencargado.Avisado, null, Guid.NewGuid(), Guid.NewGuid(), false);

        public Task<Result<IReadOnlyList<SubencargadoDto>>> ListarAsync(
            bool plataforma, Guid? tenantPropietarioVistoId, CancellationToken cancellationToken = default)
        {
            Enviados.Add((plataforma, tenantPropietarioVistoId));
            return Task.FromResult(Denegar
                ? Result.Fallo<IReadOnlyList<SubencargadoDto>>(ErroresSubencargado.SinUsuario)
                : Result.Exito<IReadOnlyList<SubencargadoDto>>([plataforma ? Fila with { TenantPropietarioId = null } : Fila]));
        }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (request is ObjetarSubencargadoCommand) Fila = Fila with { Objetado = true };
            object respuesta = request switch
            {
                ObjetarSubencargadoCommand => Result.Exito(EfectoObjecionSubencargado.ResolucionSinPenalizacionDisponible),
                AvisarCambioSubencargadoCommand when PerderRespuesta => throw new TimeoutException(),
                AvisarCambioSubencargadoCommand => Result.Exito(new ResultadoAvisoSubencargado(1, 2, 3, 4, Interrumpido)),
                ActivarSubencargadoCommand or RetirarSubencargadoCommand => Result.Exito(),
                ProponerSubencargadoCommand => Result.Exito(Guid.NewGuid()),
                _ => throw new NotSupportedException()
            };
            return Task.FromResult((TResponse)respuesta);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
