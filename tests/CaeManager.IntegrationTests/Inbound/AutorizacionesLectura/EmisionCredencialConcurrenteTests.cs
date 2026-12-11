using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task EmisionCredencialConcurrente_sin_cambios_la_credencial_permite_entrar()
    {
        var (resultado, credencial) = await EmitirParaAnaAsync();

        resultado.EsExitoso.Should().BeTrue();
        credencial.Should().NotBeNull();
        credencial!.Id.Should().Be(resultado.Valor);
        (await ComprobarEntradaAsync(credencial)).Should().Be(ResultadoComprobacionCredencial.Autorizado);
    }

    public enum CorteDeVigencia { Retirada, Cierre, Rechazo }

    [Theory]
    [InlineData(CorteDeVigencia.Retirada)]
    [InlineData(CorteDeVigencia.Cierre)]
    [InlineData(CorteDeVigencia.Rechazo)]
    public async Task EmisionCredencialConcurrente_si_la_emision_gana_el_corte_espera_y_despues_impide_entrar(CorteDeVigencia corte)
    {
        var (resultado, credencial) = await EmitirParaAnaAsync(corte, emisionPrimero: true);

        resultado.EsExitoso.Should().BeTrue();
        credencial.Should().NotBeNull();
        credencial!.Id.Should().Be(resultado.Valor);
        (await ComprobarEntradaAsync(credencial)).Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
    }

    [Theory]
    [InlineData(CorteDeVigencia.Retirada)]
    [InlineData(CorteDeVigencia.Cierre)]
    [InlineData(CorteDeVigencia.Rechazo)]
    public async Task EmisionCredencialConcurrente_sin_asignacion_o_con_contrato_cerrado_debe_rechazarse(CorteDeVigencia corte)
    {
        var (resultado, credencial) = await EmitirParaAnaAsync(corte);

        credencial.Should().BeNull();
        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
    }

    private async Task<(Result<Guid> Resultado, CredencialAcceso? Emitida)> EmitirParaAnaAsync(
        CorteDeVigencia? corte = null, bool emisionPrimero = false)
    {
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        db.TiposDocumento.Add(tipo);
        await db.SaveChangesAsync();
        db.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
            new(_vigente.Id, _contratista.Id, _deTrabajador, _vigente.Id), tipo.Id, new(_ana, "Ana Pérez", "12345678Z"),
            _hoy.AddMonths(-2), _hoy.AddYears(1), false, null,
            new($"{_lector.Id:N}/formacion.pdf", new string('a', 64)), _usuarioLector, DateTime.UtcNow));
        await db.SaveChangesAsync();

        await using var escritor = corte == CorteDeVigencia.Retirada
            ? Contexto(_contratista.Id, _usuarioContratista)
            : Contexto(_lector.Id, usuarioActual: usuario);
        Task? cambio = null;
        var guardado = new GuardadoIntercalado(db, async () =>
        {
            if (emisionPrimero)
            {
                cambio = CortarVigenciaAsync(escritor, corte!.Value);
                await EsperarBloqueoDeCredencialAsync(db, cambio);
            }
        });
        var handler = new EmitirCredencialCommandHandler(new CredencialAccesoRepository(db), db, db,
            new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), usuario, guardado, db,
            TimeProvider.System, new AutorizacionInboundQuePermite());
        Result<Guid> resultado;
        if (corte is { } primero && !emisionPrimero)
        {
            // La foto todavía ve la asignación y el contrato vigentes. El corte se confirma durante la espera.
            await using var transaccion = await escritor.Database.BeginTransactionAsync();
            await CortarVigenciaAsync(escritor, primero);
            var emision = handler.Handle(new(_contratista.Id, _ana), CancellationToken.None);
            try
            {
                await EsperarBloqueoDeCredencialAsync(escritor, emision);
            }
            finally
            {
                await transaccion.CommitAsync();
                resultado = await emision;
            }
            guardado.Alcanzado.Should().BeFalse();
        }
        else
        {
            try
            {
                resultado = await handler.Handle(new(_contratista.Id, _ana), CancellationToken.None);
            }
            finally
            {
                if (cambio is not null)
                    await cambio;
            }
            guardado.Alcanzado.Should().BeTrue();
        }

        await using var lectura = Contexto(_lector.Id, usuarioActual: usuario);
        var emitida = await new CredencialAccesoRepository(lectura).ObtenerEmitidaDelTrabajadorAsync(_contratista.Id, _ana);
        return (resultado, emitida);
    }

    private async Task CortarVigenciaAsync(CaeManagerDbContext escritor, CorteDeVigencia corte)
    {
        if (corte == CorteDeVigencia.Cierre)
        {
            var contrato = await escritor.ContratosAcceso.SingleAsync(c => c.Id == _vigente.Id);
            contrato.Finalizar(_hoy);
        }
        else if (corte == CorteDeVigencia.Retirada)
        {
            // Lo que hace RetirarTrabajadorContratoAccesoCommandHandler: cerrojo de la pareja y guardado en la misma transacción.
            await using var propia = escritor.Database.CurrentTransaction is null
                ? await escritor.Database.BeginTransactionAsync()
                : null;
            var asignacion = await escritor.AsignacionesTrabajadorContratoAcceso.SingleAsync(
                a => a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana);
            await new DecisionesTenantTecRepository(escritor).BloquearAsignacionParaRetirarAsync(_vigente.Id, _ana);
            asignacion.Retirar(_usuarioContratista, DateTime.UtcNow);
            await escritor.SaveChangesAsync();
            if (propia is not null)
                await propia.CommitAsync();
            return;
        }
        else
        {
            await using var tec = Contexto(_contratista.Id, _usuarioContratista);
            var id = await tec.AsignacionesTrabajadorContratoAcceso
                .Where(a => a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana).Select(a => a.Id).SingleAsync();
            (await new DecisorAsignacionTrabajadorTceEnBase(escritor)
                .DecidirAsync(_vigente.Id, id, confirmar: false, superarCupo: false))
                .Should().Be(RespuestaDecisionAsignacion.RechazadaTrasConfirmar);
            return;
        }
        await escritor.SaveChangesAsync();
    }

    private async Task EsperarBloqueoDeCredencialAsync(CaeManagerDbContext primero, Task segunda)
    {
        await using var observadora = new NpgsqlConnection(_cadena);
        await observadora.OpenAsync();
        await using var consulta = new NpgsqlCommand(
            "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE @pid = ANY(pg_blocking_pids(pid)))", observadora);
        consulta.Parameters.AddWithValue("pid", ((NpgsqlConnection)primero.Database.GetDbConnection()).ProcessID);
        var limite = DateTime.UtcNow.AddSeconds(15);
        while (!segunda.IsCompleted && DateTime.UtcNow < limite)
        {
            if ((bool)(await consulta.ExecuteScalarAsync())!)
                return;
            await Task.Delay(50);
        }
        if (segunda.IsCompleted)
            await segunda;
        throw new InvalidOperationException("La segunda sesión no esperó el bloqueo de la primera.");
    }

    private async Task<ResultadoComprobacionCredencial> ComprobarEntradaAsync(CredencialAcceso credencial)
    {
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var comprobador = new ComprobadorCredencialEnCentro(
            new FirmaValida(credencial, _vigente.CentroId), new CredencialAccesoRepository(db),
            new UsuarioControlAccesoCentroRepository(db), db, db, db, db,
            new AlcanceDatosServiceFalso(), usuario, new AutorizacionInboundQuePermite());
        var comprobacion = await comprobador.ComprobarAsync("prueba", _vigente.CentroId, completa: true, CancellationToken.None);
        comprobacion.Should().NotBeNull("la firma, la serie y el Centro de Trabajo son válidos");
        return comprobacion!.Resultado;
    }

    // Pausa el INSERT hasta observar que la otra sesión espera el bloqueo.
    private sealed class GuardadoIntercalado(CaeManagerDbContext db, Func<Task> antesDeGuardar) : IUnitOfWork
    {
        public bool Alcanzado { get; private set; }

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            db.CredencialesAcceso.Local.Should().ContainSingle(c => c.Estado == EstadoCredencialAcceso.Emitida);
            await antesDeGuardar();
            Alcanzado = true;
            return await db.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class FirmaValida(CredencialAcceso credencial, Guid centroId) : IFirmanteCredencialAcceso
    {
        public IReadOnlyList<string> Firmar(CredencialParaFirmar paraFirmar) => throw new NotSupportedException();
        public CredencialVerificada Verificar(string? token) =>
            new("k1", credencial.Id, credencial.Serie, [new CentroConFechaMaxima(centroId, DiaDeNegocio.Hoy().AddDays(1))]);
        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => [];
    }
}
