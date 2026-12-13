using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

public partial class NoAplicaRequisitoCommandsBajoRuntimeTests
{
    private MarcarNoAplicaRequisitoCommand Individual(Guid trabajador) =>
        new(_contrato, _requisitoN2, trabajador, "No usará la máquina", "Ana Ruiz", "Directora de PRL", _respaldo);

    private static async Task<bool> AsignadoAsync(CaeManagerDbContext contexto, Guid contrato, Guid trabajador) =>
        (await contexto.Database.SqlQuery<bool>($"""
            SELECT public.app_inbound_tce_trabajador_asignado({contrato}, {trabajador}) AS "Value"
            """).ToListAsync()).Single();

    [Fact]
    public async Task El_runtime_sin_contexto_firmado_no_puede_comprobar_asignaciones()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var consulta = new NpgsqlCommand("SELECT public.app_inbound_tce_trabajador_asignado(@contrato, @trabajador)", conexion);
        consulta.Parameters.AddWithValue("contrato", _contrato);
        consulta.Parameters.AddWithValue("trabajador", _trabajador);

        var error = await Assert.ThrowsAsync<PostgresException>(() => consulta.ExecuteScalarAsync());
        error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        error.MessageText.Should().Contain("Sin contexto firmado");
    }

    [Fact]
    public async Task La_comprobacion_en_transaccion_solo_admite_la_pareja_del_Tenant_TCE_y_no_deja_traza()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        (await AsignadoAsync(contexto, _contrato, _trabajador)).Should().BeTrue("pendiente de confirmar");
        (await AsignadoAsync(contexto, _contrato, _sinAsignar)).Should().BeFalse("existe pero nunca se asignó");
        (await AsignadoAsync(contexto, _contrato, Guid.NewGuid())).Should().BeFalse();
        (await AsignadoAsync(contexto, _otroContrato, _trabajador)).Should().BeFalse("otro contrato del mismo par de Tenants");
        await transaccion.CommitAsync();

        await using var ajeno = Contexto(_tceY.Id, _usuarioY);
        (await AsignadoAsync(ajeno, _contrato, _trabajador)).Should().BeFalse();
        await using var tec = Contexto(_tec.Id);
        (await tec.AccesosLecturaInbound.AnyAsync()).Should().BeFalse("la comprobación confirmada no lee datos personales");
    }

    private async Task DecidirAsync(CaeManagerDbContext contexto, bool confirmar)
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var id = (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync()).Id;
        var decision = await contexto.Database.SqlQuery<string>($"""
            SELECT public.app_inbound_tce_decidir_asignacion({_contrato}, {id}, {confirmar}, false) AS "Value"
            """).ToListAsync();
        decision.Single().Should().Be(confirmar ? "Confirmada" : "Rechazada");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_marcado_admite_la_Confirmada_y_descarta_la_Rechazada(bool confirmar)
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        await DecidirAsync(contexto, confirmar);

        var marcado = await Marcar(contexto).Handle(Individual(_trabajador), CancellationToken.None);

        marcado.EsExitoso.Should().Be(confirmar);
        if (!confirmar) marcado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.TrabajadorNoAsignado.Codigo);
        (await contexto.ExcepcionesRequisito.AnyAsync()).Should().Be(confirmar);
    }

    [Fact]
    public async Task Comprobar_la_asignacion_sin_transaccion_lanza()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var comprobar = () => new ContratoAccesoRepository(contexto).ComprobarAsignacionBloqueandoRetiradaAsync(_contrato, _trabajador);

        await comprobar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transacción del marcado*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_vigencia_por_suspension_o_inicio_futuro_ni_la_asignacion_confirmada_permite_el_marcado_individual(bool suspendido)
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        await DecidirAsync(contexto, confirmar: true);
        (await AsignadoAsync(contexto, _contrato, _trabajador)).Should().BeTrue();

        await using var tce = Contexto(_tceX.Id);
        var contrato = await tce.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
        if (suspendido)
            contrato.Suspender();
        else
            // Aislamos la fecha del contrato sin desplazar también el alta de la Participación.
            tce.Entry(contrato).Property(c => c.FechaInicio).CurrentValue = Hoy.AddDays(10);
        await tce.SaveChangesAsync();

        await ExigirDenegacionIndividualAsync(contexto, _trabajador);
        (await Marcar(contexto).Handle(Individual(_trabajador) with { SujetoId = null }, CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_marcado_descarta_al_Trabajador_eliminado_o_anonimizado_aunque_siga_asignado(bool anonimizar)
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        (await AsignadoAsync(contexto, _contrato, _trabajador)).Should().BeTrue();
        await using var tec = Contexto(_tec.Id);
        var trabajador = await tec.Trabajadores.SingleAsync(t => t.Id == _trabajador);
        if (anonimizar)
            trabajador.Anonimizar(DateTime.UtcNow);
        else
            trabajador.MarcarComoEliminado(_usuarioTec);
        await tec.SaveChangesAsync();

        await ExigirDenegacionIndividualAsync(contexto, _trabajador);
    }

    [Fact]
    public async Task El_marcado_descarta_la_asignacion_al_mismo_contrato_con_otro_Centro()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var otroCentro = await contexto.ContratosAcceso.Where(c => c.Id == _otroContrato).Select(c => c.CentroId).SingleAsync();
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _tceX.Id, _contrato, otroCentro, _sinAsignar, _usuarioTec, DateTime.UtcNow));
        await tec.SaveChangesAsync();

        await ExigirDenegacionIndividualAsync(contexto, _sinAsignar);
    }

    private async Task ExigirDenegacionIndividualAsync(CaeManagerDbContext contexto, Guid trabajador)
    {
        var marcado = await Marcar(contexto).Handle(Individual(trabajador), CancellationToken.None);
        marcado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.TrabajadorNoAsignado.Codigo);
        (await contexto.ExcepcionesRequisito.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task La_revocacion_del_par_impide_el_marcado_individual_pero_no_el_de_todo_el_contrato()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        (await AsignadoAsync(contexto, _contrato, _trabajador)).Should().BeTrue();
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        tec.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_tceX.Id, _usuarioTec, DateTime.UtcNow));
        await tec.SaveChangesAsync();

        (await AsignadoAsync(contexto, _contrato, _trabajador)).Should().BeFalse();
        var individual = Individual(_trabajador);
        var denegado = await Marcar(contexto).Handle(individual, CancellationToken.None);
        denegado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.TrabajadorNoAsignado.Codigo);
        (await Marcar(contexto).Handle(individual with { SujetoId = null }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await contexto.ExcepcionesRequisito.SingleAsync()).SujetoId.Should().BeNull();
    }

    [Fact]
    public async Task La_comprobacion_espera_al_rechazo_en_curso_y_al_confirmarse_descarta_la_asignacion()
    {
        await using var decision = Contexto(_tceX.Id, _usuarioX);
        await using var rechazo = await decision.Database.BeginTransactionAsync();
        await DecidirAsync(decision, confirmar: false);

        // El rechazo también bloquea el contrato. Aislamos el FOR SHARE de la asignación sin tomar el del contrato.
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        var pid = await contexto.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        var comprobacion = new ContratoAccesoRepository(contexto).ComprobarAsignacionBloqueandoRetiradaAsync(_contrato, _trabajador);
        await using var observadora = new NpgsqlConnection(_cadena);
        await observadora.OpenAsync();
        await EsperarAQueEspereAOtraTransaccionAsync(observadora, pid, comprobacion);
        await rechazo.CommitAsync();

        (await comprobacion.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeFalse();
    }

    [Fact]
    public async Task El_marcado_espera_a_la_retirada_en_curso_y_al_confirmarse_no_inserta()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        await using var retirada = await tec.Database.BeginTransactionAsync();
        (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync()).Retirar(_usuarioTec, DateTime.UtcNow);
        await tec.SaveChangesAsync();

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        await contexto.Database.OpenConnectionAsync();
        var pid = await contexto.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        var marcado = Marcar(contexto).Handle(Individual(_trabajador), CancellationToken.None);
        await using var observadora = new NpgsqlConnection(_cadena);
        await observadora.OpenAsync();
        await EsperarAQueEspereAOtraTransaccionAsync(observadora, pid, marcado);
        await retirada.CommitAsync();

        var resultado = await marcado.WaitAsync(TimeSpan.FromSeconds(30));
        resultado.Error.Codigo.Should().Be(NoAplicaRequisitoErrores.TrabajadorNoAsignado.Codigo);
        (await contexto.ExcepcionesRequisito.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task La_retirada_espera_hasta_que_se_confirma_el_marcado()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        var marcado = await Marcar(contexto).Handle(Individual(_trabajador), CancellationToken.None);
        marcado.EsExitoso.Should().BeTrue(marcado.Error.Mensaje);

        await using var tec = Contexto(_tec.Id, _usuarioTec);
        await tec.Database.OpenConnectionAsync();
        var pid = await tec.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync()).Retirar(_usuarioTec, DateTime.UtcNow);
        var retirada = tec.SaveChangesAsync();
        await using var observadora = new NpgsqlConnection(_cadena);
        await observadora.OpenAsync();
        await EsperarAQueEspereAOtraTransaccionAsync(observadora, pid, retirada);
        await transaccion.CommitAsync();
        await retirada.WaitAsync(TimeSpan.FromSeconds(30));

        (await AsignadoAsync(contexto, _contrato, _trabajador)).Should().BeFalse();
        (await contexto.ExcepcionesRequisito.SingleAsync()).Id.Should().Be(marcado.Valor);
    }

    [Fact]
    public async Task El_Down_retira_la_funcion_y_el_Up_restituye_su_ejecucion_al_runtime()
    {
        var migracion = new AnadeComprobacionAsignadoAlContratoInbound();
        await using var propietario = Contexto(_tceX.Id);
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        (await AsignadoAsync(contexto, _contrato, _trabajador)).Should().BeTrue();

        await propietario.Database.ExecuteSqlRawAsync(migracion.DownOperations.OfType<SqlOperation>().Single().Sql);
        var error = await Assert.ThrowsAsync<PostgresException>(() => AsignadoAsync(contexto, _contrato, _trabajador));
        error.SqlState.Should().Be(PostgresErrorCodes.UndefinedFunction);

        await propietario.Database.ExecuteSqlRawAsync(migracion.UpOperations.OfType<SqlOperation>().Single().Sql);
        (await AsignadoAsync(contexto, _contrato, _trabajador)).Should().BeTrue();
    }
}
