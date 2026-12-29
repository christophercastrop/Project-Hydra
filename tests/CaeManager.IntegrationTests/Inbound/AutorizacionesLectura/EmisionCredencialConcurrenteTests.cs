using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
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
        var (resultado, credencial) = await EmitirParaAnaConCorteAsync();

        resultado.EsExitoso.Should().BeTrue();
        credencial.Should().NotBeNull();
        credencial!.Id.Should().Be(resultado.Valor);
        (await ComprobarEntradaAsync(credencial)).Should().Be(ResultadoComprobacionCredencial.Autorizado);
    }

    public enum CorteDeVigencia { Retirada, Cierre, Rechazo, BajaCentro, CambioDocumento, RechazoEvidencia, BajaEvidencia }

    /// <summary>
    /// A-4 (DECISION_LOG 2026-12-12): con el Centro del contrato ya dado de baja, la emisión no llega al guardado. Lo frenan la
    /// instantánea (<c>CentrosVigentes</c>) y la relectura bajo bloqueo; esta prueba solo fija que las dos se traducen y corren
    /// bajo runtime. Que la instantánea sola lo frene lo fija la prueba unitaria de <c>CredencialesAccesoTests</c>.
    /// </summary>
    [Fact]
    public async Task EmisionCredencialConcurrente_con_el_Centro_ya_dado_de_baja_no_emite()
    {
        var (resultado, credencial) = await EmitirParaAnaConCorteAsync(centroDadoDeBajaAntes: true);

        credencial.Should().BeNull();
        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
    }

    /// <summary>
    /// A-4: la emisión que ya tiene el Centro bloqueado (FOR SHARE) hace esperar a la baja hasta su COMMIT; el helper falla si
    /// la baja no llega a esperar a la emisión. La emisión, anterior a la baja, se guarda.
    /// </summary>
    [Fact]
    public async Task EmisionCredencialConcurrente_si_la_emision_gana_a_la_baja_del_Centro_la_baja_espera()
    {
        var (resultado, credencial) = await EmitirParaAnaConCorteAsync(CorteDeVigencia.BajaCentro, emisionPrimero: true);

        resultado.EsExitoso.Should().BeTrue();
        credencial.Should().NotBeNull();
        await using var lectura = Contexto(_lector.Id, usuarioActual: new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id));
        (await lectura.Centros.IgnoreQueryFilters().Where(c => c.Id == _vigente.CentroId).Select(c => c.EstaEliminado).SingleAsync())
            .Should().BeTrue("la baja se confirmó después de la emisión");
    }

    [Theory]
    [InlineData(CorteDeVigencia.Retirada)]
    [InlineData(CorteDeVigencia.Cierre)]
    [InlineData(CorteDeVigencia.Rechazo)]
    [InlineData(CorteDeVigencia.CambioDocumento)]
    public async Task EmisionCredencialConcurrente_si_la_emision_gana_el_corte_espera_y_despues_impide_entrar(CorteDeVigencia corte)
    {
        var (resultado, credencial) = await EmitirParaAnaConCorteAsync(corte, emisionPrimero: true);

        resultado.EsExitoso.Should().BeTrue();
        credencial.Should().NotBeNull();
        credencial!.Id.Should().Be(resultado.Valor);
        (await ComprobarEntradaAsync(credencial)).Should().Be(ResultadoComprobacionCredencial.NoAutorizado);
    }

    [Theory]
    [InlineData(CorteDeVigencia.RechazoEvidencia)]
    [InlineData(CorteDeVigencia.BajaEvidencia)]
    public async Task La_evidencia_aceptada_en_la_foto_ya_no_acredita_si_se_rechaza_o_elimina_antes_del_bloqueo(CorteDeVigencia corte)
    {
        var (resultado, credencial) = await EmitirParaAnaConCorteAsync(corte);

        credencial.Should().BeNull();
        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
    }

    [Theory]
    [InlineData(CorteDeVigencia.Retirada)]
    [InlineData(CorteDeVigencia.Cierre)]
    [InlineData(CorteDeVigencia.Rechazo)]
    [InlineData(CorteDeVigencia.BajaCentro)]
    public async Task EmisionCredencialConcurrente_sin_asignacion_o_con_contrato_cerrado_debe_rechazarse(CorteDeVigencia corte)
    {
        var (resultado, credencial) = await EmitirParaAnaConCorteAsync(corte);

        credencial.Should().BeNull();
        resultado.Error.Should().Be(CredencialAccesoErrores.NoEncontrada);
    }

    private async Task<(Result<Guid> Resultado, CredencialAcceso? Emitida)> EmitirParaAnaConCorteAsync(
        CorteDeVigencia? corte = null, bool emisionPrimero = false, bool centroDadoDeBajaAntes = false)
    {
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var tipo = await db.TiposDocumento.SingleAsync(t => t.Nombre == PedidosDelCentroDePrueba.Formacion.Nombre);
        db.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
            new(_vigente.Id, _contratista.Id, _deTrabajador, _vigente.Id), tipo.Id, new(_ana, "Ana Pérez", "12345678Z"),
            _hoy.AddMonths(-2), _hoy.AddYears(1), false, null,
            new($"{_lector.Id:N}/formacion.pdf", new string('a', 64)), _usuarioLector, DateTime.UtcNow));
        await db.SaveChangesAsync();
        if (centroDadoDeBajaAntes)
        {
            await using var baja = Contexto(_lector.Id, usuarioActual: usuario);
            await CortarVigenciaAsync(baja, CorteDeVigencia.BajaCentro);
        }

        await using var escritor = corte switch
        {
            CorteDeVigencia.Retirada or CorteDeVigencia.CambioDocumento => Contexto(_contratista.Id, _usuarioContratista),
            // Solo la preparación de la baja lógica usa el propietario: runtime no puede escribir EstaEliminado.
            CorteDeVigencia.BajaEvidencia => Contexto(_lector.Id),
            _ => Contexto(_lector.Id, usuarioActual: usuario),
        };
        // Las dos conexiones se abren antes: EF ya no las suelta, y el PID de cada participante queda fijo para comprobar
        // la espera por la pareja exacta.
        await db.Database.OpenConnectionAsync();
        await escritor.Database.OpenConnectionAsync();
        var pidEmision = Pid(db);
        var pidCorte = Pid(escritor);
        pidEmision.Should().NotBe(pidCorte);
        Task? cambio = null;
        var guardado = new GuardadoIntercalado(db, async () =>
        {
            if (emisionPrimero)
            {
                cambio = CortarVigenciaAsync(escritor, corte!.Value);
                await EsperarBloqueoAsync(bloqueante: pidEmision, bloqueada: pidCorte, cambio);
            }
        });
        var handler = new EmitirCredencialCommandHandler(new CredencialAccesoRepository(db), db, db,
            new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), usuario, guardado, db,
            TimeProvider.System, new AutorizacionInboundQuePermite());
        Result<Guid> resultado;
        if (corte is { } primero && !emisionPrimero)
        {
            // La foto todavía ve la asignación y el contrato vigentes. El corte se confirma cuando la emisión ya espera.
            Task<Result<Guid>>? emision = null;
            try
            {
                await CortarVigenciaAsync(escritor, primero, antesDeConfirmar: async () =>
                {
                    emision = handler.Handle(new(_contratista.Id, _ana), CancellationToken.None);
                    await EsperarBloqueoAsync(bloqueante: pidCorte, bloqueada: pidEmision, emision);
                });
            }
            catch
            {
                // El corte se deshizo y soltó lo que tenía: la emisión termina sola y el fallo original es el que cuenta.
                if (emision is not null)
                    await Task.WhenAny(emision);
                throw;
            }
            emision.Should().NotBeNull("el corte llega a su COMMIT solo después de lanzar la emisión");
            resultado = await emision!;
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
            guardado.Alcanzado.Should().Be(!centroDadoDeBajaAntes);
        }

        await using var lectura = Contexto(_lector.Id, usuarioActual: usuario);
        var emitida = await new CredencialAccesoRepository(lectura).ObtenerEmitidaDelTrabajadorAsync(_contratista.Id, _ana);
        return (resultado, emitida);
    }

    /// <param name="antesDeConfirmar">Si tiene valor, corre con el corte ya escrito y sus bloqueos tomados, antes del COMMIT.</param>
    private async Task CortarVigenciaAsync(CaeManagerDbContext escritor, CorteDeVigencia corte, Func<Task>? antesDeConfirmar = null)
    {
        if (corte == CorteDeVigencia.Retirada)
        {
            // El handler real, con su ITransaccionDeComando: el cerrojo de la pareja y el guardado van en la transacción que
            // abre él. La pausa va tras el guardado y antes de su COMMIT: si el guardado o el cerrojo salieran de esa
            // transacción, la emisión ya no esperaría y EsperarBloqueoAsync fallaría.
            var asignacion = await escritor.AsignacionesTrabajadorContratoAcceso
                .Where(a => a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana).Select(a => a.Id).SingleAsync();
            (await RetiradaDelTec(escritor, antesDeConfirmar)
                    .Handle(
                        new RetirarTrabajadorContratoAccesoCommand(asignacion, EstadoAsignacionTrabajadorContrato.Confirmada),
                        CancellationToken.None))
                .EsExitoso.Should().BeTrue();
            return;
        }

        await using var transaccion = await escritor.Database.BeginTransactionAsync();
        if (corte == CorteDeVigencia.CambioDocumento)
        {
            var ana = await escritor.Trabajadores.SingleAsync(t => t.Id == _ana);
            ana.CorregirDocumentoIdentidad("87654321X");
            await escritor.SaveChangesAsync();
        }
        else if (corte is CorteDeVigencia.RechazoEvidencia or CorteDeVigencia.BajaEvidencia)
        {
            var evidencia = await escritor.EvidenciasInbound.SingleAsync(e => e.ContratoAccesoId == _vigente.Id && e.TrabajadorOrigenId == _ana);
            if (corte == CorteDeVigencia.RechazoEvidencia)
                evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _usuarioLector, DateTime.UtcNow);
            else
                evidencia.MarcarComoEliminado(_usuarioLector);
            await escritor.SaveChangesAsync();
        }
        else if (corte == CorteDeVigencia.Cierre)
        {
            var contrato = await escritor.ContratosAcceso.SingleAsync(c => c.Id == _vigente.Id);
            contrato.Finalizar(_hoy);
            await escritor.SaveChangesAsync();
        }
        else if (corte == CorteDeVigencia.BajaCentro)
        {
            // La baja lógica es un UPDATE de la fila del Centro, como EliminarCentroCommandHandler.
            var centro = await escritor.Centros.SingleAsync(c => c.Id == _vigente.CentroId);
            centro.MarcarComoEliminado(_usuarioLector);
            await escritor.SaveChangesAsync();
        }
        else
        {
            await using var tec = Contexto(_contratista.Id, _usuarioContratista);
            var id = await tec.AsignacionesTrabajadorContratoAcceso
                .Where(a => a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana).Select(a => a.Id).SingleAsync();
            (await new DecisorAsignacionTrabajadorTceEnBase(escritor)
                .DecidirAsync(_vigente.Id, id, confirmar: false))
                .Should().Be(RespuestaDecisionAsignacion.RechazadaTrasConfirmar);
        }
        if (antesDeConfirmar is not null)
            await antesDeConfirmar();
        await transaccion.CommitAsync();
    }

    /// <summary>
    /// <see cref="RetirarTrabajadorContratoAccesoCommandHandler"/> con su <see cref="TransaccionDeComando"/> real sobre la
    /// conexión del Tenant TEC. La autoridad no se prueba aquí (la prueban <c>DecisionesTenantTecCommandsBajoRuntimeTests</c>):
    /// solo su Administrador, que lo es de verdad en la siembra, pasa el predicado de cuenta.
    /// </summary>
    private RetirarTrabajadorContratoAccesoCommandHandler RetiradaDelTec(CaeManagerDbContext escritor, Func<Task>? antesDeConfirmar) =>
        new(new AutorizacionInboundQuePermite(), new SinSesionPrivilegiadaEnRetirada(),
            new ActorDeLaRetirada(ActorAuditoria.Normal(_usuarioContratista)),
            new CurrentUserServiceFalso(_usuarioContratista, Roles.Administrador, tenantOrigenId: _contratista.Id),
            new TenantActualAmbiental { TenantId = _contratista.Id },
            new SoloAdministradorDelTec(_usuarioContratista, _contratista.Id),
            new DecisionesTenantTecRepository(escritor), new TransaccionDeComando(escritor),
            new GuardadoAntesDeConfirmar(escritor, antesDeConfirmar), escritor, TimeProvider.System);

    private static int Pid(CaeManagerDbContext contexto) => ((NpgsqlConnection)contexto.Database.GetDbConnection()).ProcessID;

    /// <summary>
    /// Espera a ver la pareja exacta: la sesión <paramref name="bloqueada"/> espera un bloqueo y
    /// <c>pg_blocking_pids</c> la da bloqueada por la sesión <paramref name="bloqueante"/>. Una espera ajena no cuenta.
    /// </summary>
    private async Task EsperarBloqueoAsync(int bloqueante, int bloqueada, Task tareaBloqueada)
    {
        await using var observadora = new NpgsqlConnection(_cadena);
        await observadora.OpenAsync();
        await using var consulta = new NpgsqlCommand("SELECT @bloqueante = ANY(pg_blocking_pids(@bloqueada))", observadora);
        consulta.Parameters.AddWithValue("bloqueante", bloqueante);
        consulta.Parameters.AddWithValue("bloqueada", bloqueada);
        var limite = DateTime.UtcNow.AddSeconds(15);
        while (!tareaBloqueada.IsCompleted && DateTime.UtcNow < limite)
        {
            if ((bool)(await consulta.ExecuteScalarAsync())!)
                return;
            await Task.Delay(50);
        }
        if (tareaBloqueada.IsCompleted)
            await tareaBloqueada;
        throw new InvalidOperationException($"La sesión {bloqueada} no llegó a esperar el bloqueo de la sesión {bloqueante}.");
    }

    private async Task<ResultadoComprobacionCredencial> ComprobarEntradaAsync(CredencialAcceso credencial)
    {
        var usuario = new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: _lector.Id);
        await using var db = Contexto(_lector.Id, usuarioActual: usuario);
        var comprobador = new ComprobadorCredencialEnCentro(
            new FirmaValida(credencial, _vigente.CentroId), new CredencialAccesoRepository(db),
            new UsuarioControlAccesoCentroRepository(db), db, db, db, db,
            new AlcanceDatosServiceFalso(), usuario, new AutorizacionInboundQuePermite());
        var comprobacion = await comprobador.ComprobarAsync("prueba", _vigente.CentroId, completa: true, DiaDeNegocio.Hoy(), CancellationToken.None);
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

    // Guarda de verdad y, con el cerrojo de la retirada todavía tomado, deja hacer algo antes de que el handler confirme.
    private sealed class GuardadoAntesDeConfirmar(CaeManagerDbContext db, Func<Task>? antesDeConfirmar) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var filas = await db.SaveChangesAsync(cancellationToken);
            if (antesDeConfirmar is not null)
                await antesDeConfirmar();
            return filas;
        }
    }

    private sealed class SinSesionPrivilegiadaEnRetirada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    private sealed class ActorDeLaRetirada(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SoloAdministradorDelTec(Guid administrador, Guid tenantTec) : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(usuarioId == administrador && tenantId == tenantTec);
    }

    private sealed class FirmaValida(CredencialAcceso credencial, Guid centroId) : IFirmanteCredencialAcceso
    {
        public IReadOnlyList<string> Firmar(CredencialParaFirmar paraFirmar) => throw new NotSupportedException();
        public CredencialVerificada Verificar(string? token) =>
            new("k1", credencial.Id, credencial.Serie, [new CentroConFechaMaxima(centroId, DiaDeNegocio.Hoy().AddDays(1))]);
        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => [];
    }
}
