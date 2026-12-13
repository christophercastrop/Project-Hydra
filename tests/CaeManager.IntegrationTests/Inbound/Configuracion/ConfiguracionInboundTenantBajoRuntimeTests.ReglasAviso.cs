using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Configuracion;

public partial class ConfiguracionInboundTenantBajoRuntimeTests
{
    [Fact]
    public async Task Dos_primeras_pausas_de_la_misma_serie_compiten_por_el_indice_y_solo_una_se_audita()
    {
        await using var a = Contexto(_tceX.Id, _usuarioX, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioX)));
        await using var b = Contexto(_tceX.Id, _usuarioX, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioX)));
        var serie = (await LeerReglasAsync(a)).Reglas.First();
        var comando = new GuardarReglaAvisoInboundCommand(AccionReglaAviso.Pausar, serie.Referencia);
        var listaA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listaB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primera = new GuardadoSimultaneo(a, listaA, listaB.Task);
        var segunda = new GuardadoSimultaneo(b, listaB, listaA.Task);
        var resultados = await Task.WhenAll(
            GuardarReglaAsync(a, comando, primera),
            GuardarReglaAsync(b, comando, segunda));

        resultados.Should().ContainSingle(r => r.EsExitoso);
        resultados.Single(r => r.EsFallido).Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        var perdedora = new[] { primera, segunda }.Single(u => u.Error is not null);
        perdedora.Error!.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        perdedora.Error!.ConstraintName.Should().Be("UX_ReglasAvisoInbound_Serie");
        perdedora.Contexto.ChangeTracker.Entries().Should().BeEmpty();

        var pantalla = await LeerReglasAsync(a);
        pantalla.Reglas.Should().ContainSingle(r => r.Ajustes.Nombre == serie.Ajustes.Nombre && !r.Activa);
        pantalla.Historial.Should().ContainSingle().Which.Accion.Should().Be(AccionReglaAviso.Pausar);
    }

    [Fact]
    public async Task El_alta_con_vinculos_y_su_historial_solo_son_accesibles_desde_el_Tenant_propietario()
    {
        var (norte, sur) = await CrearCentrosAsync(_tceX.Id);
        var (otro, _) = await CrearCentrosAsync(_tceY.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioX)));
        await using var y = Contexto(_tceY.Id, _usuarioY, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioY)));
        var ajustes = new AjustesReglaAviso("Carga", false, DisparadorAvisoInbound.DocumentoNuevo, 0, 0,
            [], null, false, true, false, false, [norte, sur], "Asunto", "Cuerpo");
        (await GuardarReglaAsync(x, new(AccionReglaAviso.Crear, null, ajustes))).EsExitoso.Should().BeTrue();
        var propia = (await LeerReglasAsync(x)).Reglas.Single(r => !r.Ajustes.DeSerie);
        var id = propia.Referencia.Id!.Value;
        propia.Ajustes.Centros.Should().BeEquivalentTo([norte, sur]);
        (await GuardarReglaAsync(y, new(AccionReglaAviso.Retirar, propia.Referencia)))
            .Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        (await GuardarReglaAsync(y, new(AccionReglaAviso.Crear, null, ajustes))).Error.Should().Be(ErroresReglaAviso.Seleccion);
        (await GuardarReglaAsync(y, new(AccionReglaAviso.Crear, null, ajustes with { Centros = [otro] })))
            .EsExitoso.Should().BeTrue();
        var ajena = await LeerReglasAsync(y);
        ajena.Centros.Should().NotContain(c => c.Id == norte || c.Id == sur);
        ajena.Reglas.Single(r => !r.Ajustes.DeSerie).Ajustes.Centros.Should().Equal(otro);
        ajena.Historial.Should().ContainSingle().Which.ReglaId.Should().NotBe(id);
        (await y.ReglasAvisoInbound.IgnoreQueryFilters().AnyAsync(r => r.Id == id)).Should().BeFalse();
        (await y.ReglasAvisoCentrosInbound.IgnoreQueryFilters().Select(c => c.CentroId).ToListAsync()).Should().Equal(otro);

        var vista = await LeerReglasAsync(x);
        vista.Historial.Should().ContainSingle().Which.ReglaId.Should().Be(id);
        vista.Reglas.Single(r => !r.Ajustes.DeSerie).Activa.Should().BeTrue();
    }

    [Fact]
    public async Task La_baja_logica_del_ultimo_centro_permite_corregir_la_regla_sin_perder_el_vinculo()
    {
        var (anterior, nuevo) = await CrearCentrosAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioX)));
        var ajustes = new AjustesReglaAviso("Carga", false, DisparadorAvisoInbound.DocumentoNuevo, 0, 0,
            [], null, false, true, false, false, [anterior], "Asunto", "Cuerpo");
        (await GuardarReglaAsync(x, new(AccionReglaAviso.Crear, null, ajustes))).EsExitoso.Should().BeTrue();
        (await x.Centros.SingleAsync(c => c.Id == anterior)).MarcarComoEliminado(_usuarioX);
        await x.SaveChangesAsync();

        var regla = (await LeerReglasAsync(x)).Reglas.Single(r => !r.Ajustes.DeSerie);
        regla.Ajustes.Centros.Should().BeEmpty();
        regla.SoloLectura.Should().BeFalse();
        (await GuardarReglaAsync(x, new(AccionReglaAviso.Editar, regla.Referencia, regla.Ajustes)))
            .Error.Should().Be(ErroresReglaAviso.Seleccion);
        (await GuardarReglaAsync(x, new(AccionReglaAviso.Editar, regla.Referencia, ajustes with { Centros = [nuevo] })))
            .EsExitoso.Should().BeTrue();
        (await x.ReglasAvisoCentrosInbound.Select(c => c.CentroId).ToListAsync()).Should().BeEquivalentTo([anterior, nuevo]);
        var corregida = await LeerReglasAsync(x);
        corregida.Historial.First().Accion.Should().Be(AccionReglaAviso.Editar);
        var actual = corregida.Reglas.Single(r => !r.Ajustes.DeSerie);
        actual.Ajustes.Centros.Should().Equal(nuevo);
        var todos = ajustes with { TodosLosCentros = true, Centros = [] };
        (await GuardarReglaAsync(x, new(AccionReglaAviso.Editar, actual.Referencia, todos))).EsExitoso.Should().BeTrue();
        (await x.ReglasAvisoCentrosInbound.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task El_cursor_recupera_cada_hecho_una_vez_incluso_despues_de_retirar_la_regla()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioX)));
        var ajustes = new AjustesReglaAviso("Carga", false, DisparadorAvisoInbound.DocumentoNuevo, 0, 0,
            [], null, false, true, false, true, [], "Asunto", "Cuerpo");
        (await GuardarReglaAsync(x, new(AccionReglaAviso.Crear, null, ajustes))).EsExitoso.Should().BeTrue();
        var acciones = new List<AccionReglaAviso> { AccionReglaAviso.Crear };
        for (var i = 0; i < ObtenerReglasAvisoInboundQuery.TamanoPagina; i++)
        {
            var regla = (await LeerReglasAsync(x)).Reglas.Single(r => !r.Ajustes.DeSerie);
            var accion = regla.Activa ? AccionReglaAviso.Pausar : AccionReglaAviso.Reanudar;
            (await GuardarReglaAsync(x, new(accion, regla.Referencia))).EsExitoso.Should().BeTrue();
            acciones.Add(accion);
        }
        var actual = (await LeerReglasAsync(x)).Reglas.Single(r => !r.Ajustes.DeSerie);
        (await GuardarReglaAsync(x, new(AccionReglaAviso.Retirar, actual.Referencia))).EsExitoso.Should().BeTrue();
        acciones.Add(AccionReglaAviso.Retirar);

        var primera = await LeerReglasAsync(x);
        primera.Reglas.Should().OnlyContain(r => r.Ajustes.DeSerie);
        primera.Historial.Should().HaveCount(ObtenerReglasAvisoInboundQuery.TamanoPagina);
        primera.Siguiente.Should().Be(new CursorAvisos(primera.Historial[^1].FechaUtc, primera.Historial[^1].Id));
        var segunda = await LeerReglasAsync(x, primera.Siguiente);
        segunda.Siguiente.Should().BeNull();
        var historial = primera.Historial.Concat(segunda.Historial).ToList();
        historial.Select(c => c.Id).Should().OnlyHaveUniqueItems();
        historial.Should().OnlyContain(c => c.ReglaId == actual.Referencia.Id);
        historial.Should().OnlyContain(c => c.NombreRetirada == ajustes.Nombre);
        historial.Select(c => c.Accion).Should().Equal(acciones.AsEnumerable().Reverse());
    }

    private static async Task<ReglasAvisoDto> LeerReglasAsync(CaeManagerDbContext contexto, CursorAvisos? cursor = null) =>
        (await new ObtenerReglasAvisoInboundQueryHandler(new AutorizacionInboundQuePermite(), new LineaVigente(),
            new AlcanceDatosServiceFalso(), new ReglasAvisoInboundRepository(contexto), TimeProvider.System)
            .Handle(new(cursor), default)).Valor;

    private static Task<Result> GuardarReglaAsync(CaeManagerDbContext contexto, GuardarReglaAvisoInboundCommand comando,
        IUnitOfWork? unidad = null) =>
        new GuardarReglaAvisoInboundCommandHandler(new AutorizacionInboundQuePermite(), new LineaVigente(),
            new AlcanceDatosServiceFalso(), new ReglasAvisoInboundRepository(contexto), unidad ?? contexto, contexto, TimeProvider.System)
            .Handle(comando, default);

    private sealed class LineaVigente : ISender
    {
        public Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default) =>
            request is LineaInboundVigenteQuery ? Task.FromResult((T)(object)true) : throw new NotSupportedException();

        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class GuardadoSimultaneo(CaeManagerDbContext contexto, TaskCompletionSource propia, Task ajena) : IUnitOfWork
    {
        public CaeManagerDbContext Contexto { get; } = contexto;
        public PostgresException? Error { get; private set; }

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            // Ambos comandos han comprobado que la serie sigue sin personalizar.
            propia.SetResult();
            await ajena.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            try
            {
                return await Contexto.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException error)
            {
                Error = error;
                throw;
            }
        }
    }
}
