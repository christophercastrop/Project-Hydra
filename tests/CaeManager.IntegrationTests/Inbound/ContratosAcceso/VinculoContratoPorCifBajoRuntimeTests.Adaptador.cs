using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// Los adaptadores de la aplicación sobre la misma siembra (<see cref="VinculoContratoPorCifEnBase"/> y
/// <see cref="TenantTecDeReferenciaElegibleEnBase"/>), con el DbContext de runtime y el contexto firmado por su interceptor,
/// como en producción. El vínculo por CIF no pasa por <c>AuditoriaInterceptor</c>: su única auditoría es la fila
/// «Modificado» que escribe el adaptador, y la fija este test.
/// </summary>
public partial class VinculoContratoPorCifBajoRuntimeTests
{
    private static Task<bool> CarteraVigente(CancellationToken _) => Task.FromResult(true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_CIF_distinto_del_confirmado_exige_reconfirmar_sin_cotejo_ni_auditoria(bool esperarAlCambio)
    {
        await using var contexto = ContextoRuntime(_tce.Id);
        var contrato = await contexto.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contrato);
        var empresaId = contrato.EmpresaContratistaId;
        await using var edicion = ContextoRuntime(_tce.Id);
        var guarda = new UsoCifEmpresaContratistaEnBase(edicion);

        async Task CambiarCifAsync(string cif)
        {
            var cambio = await guarda.EjecutarConContratosBloqueadosAsync(empresaId, async (bloqueado, ct) =>
            {
                bloqueado.Should().BeFalse();
                var empresa = await edicion.Empresas.SingleAsync(e => e.Id == empresaId, ct);
                empresa.Actualizar(empresa.RazonSocial, cif, empresa.Cnae, empresa.ConvenioAplicable, empresa.EsActividadAnexoI);
                await edicion.SaveChangesAsync(ct);
                return Result.Exito();
            });
            cambio.EsExitoso.Should().BeTrue();
        }

        // Al abrir se ve otro CIF. El nuevo sí resolvería un Tenant elegible si se omitiera la comparación.
        await CambiarCifAsync("B12345674");
        var visto = await contexto.Empresas.AsNoTracking().Where(e => e.Id == empresaId).Select(e => e.Cif!).SingleAsync();
        visto.Should().Be("B12345674");
        var cartera = new CarteraMemoizada(contrato.ClienteEmpresarialId);
        var handler = new VincularTenantContratistaCommandHandler(new ContratoAccesoRepository(contexto),
            cartera, new PuertaQuePermite(), new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora)), cartera);

        await using var transaccion = await edicion.Database.BeginTransactionAsync();
        await CambiarCifAsync(CifTec);
        if (!esperarAlCambio)
            await transaccion.CommitAsync();

        var intento = handler.Handle(new(_contrato, contrato.Version, visto), default);
        if (esperarAlCambio)
        {
            await EsperarABloqueoAsync("transactionid", intento);
            await transaccion.CommitAsync();
        }

        (await intento).Error.Should().Be(VinculoTenantContratistaErrores.CifModificado);
        await ComprobarReversionAsync(_tce.Id, _contrato, contrato.Version);

        // Con la misma Version, solo una confirmación nueva permite vincular y deja una única traza.
        (await handler.Handle(new(_contrato, contrato.Version, CifTec), default)).EsExitoso.Should().BeTrue();
        await ComprobarVinculoUnicoAsync();
    }

    [Fact]
    public async Task El_CIF_correcto_no_suple_la_Version_obsoleta_bajo_bloqueo()
    {
        var version = await VersionAsync(_contrato);
        await using var contexto = ContextoRuntime(_tce.Id);
        var vinculo = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));

        (await vinculo.VincularAsync(_contrato, Guid.NewGuid(), CifTec, CarteraVigente))
            .Should().Be(ResultadoVinculoPorCif.ConflictoVersion);
        await ComprobarReversionAsync(_tce.Id, _contrato, version);
    }

    [Fact]
    public async Task En_el_mismo_contexto_la_ficha_ve_el_vinculo_y_el_siguiente_comando_acepta_la_version_nueva()
    {
        await using var contexto = ContextoRuntime(_tce.Id);
        var ficha = new ObtenerContratoAccesoPorIdQueryHandler(contexto, new AlcanceDatosServiceFalso(),
            PoliticaNotaInternaPruebas.Con(Roles.Administrador), new PuertaQuePermite());
        var inicial = (await ficha.Handle(new(_contrato), default))!;
        inicial.Vinculado.Should().BeFalse();
        inicial.Participaciones.Should().ContainSingle();

        var repositorio = new ContratoAccesoRepository(contexto);
        var seguido = (await repositorio.ObtenerConParticipacionesPorIdAsync(_contrato))!;
        seguido.Participaciones.Single().TenantContratistaId.Should().BeNull();
        var otro = await repositorio.ObtenerPorIdAsync(_contratoSinTenant);
        var cartera = new CarteraMemoizada(inicial.ClienteEmpresarialId);
        var vincular = new VincularTenantContratistaCommandHandler(repositorio, cartera, new PuertaQuePermite(),
            new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora)), cartera);
        (await vincular.Handle(new(_contrato, inicial.Version, CifTec), default)).EsExitoso.Should().BeTrue();

        var actual = (await ficha.Handle(new(_contrato), default))!;
        actual.Vinculado.Should().BeTrue();
        actual.Version.Should().NotBe(inicial.Version);
        (await repositorio.ObtenerPorIdAsync(_contratoSinTenant)).Should().BeSameAs(otro);
        await EditarNotasAsync(contexto, actual.Version);
        var editado = (await repositorio.ObtenerConParticipacionesPorIdAsync(_contrato))!;
        editado.Participaciones.Single().TenantContratistaId.Should().Be(_tec.Id);
        editado.Notas.Should().Be("Revisión");
    }

    [Fact]
    public async Task Tras_editar_notas_y_cambiar_otra_persona_el_fin_el_comando_vincula_con_la_version_de_la_ficha()
    {
        await using var contexto = ContextoRuntime(_tce.Id);
        await EditarNotasAsync(contexto, await VersionAsync(_contrato));
        var seguido = contexto.ContratosAcceso.Local.Single(c => c.Id == _contrato);
        var fin = seguido.FechaInicio.AddDays(40);
        await using (var otro = ContextoRuntime(_tce.Id))
        {
            var contrato = (await new ContratoAccesoRepository(otro).ObtenerConParticipacionesPorIdAsync(_contrato))!;
            contrato.Actualizar(fin, CambioNotasContrato.Conservar, _gestora, DateTime.UtcNow);
            await otro.SaveChangesAsync();
        }

        var ficha = new ObtenerContratoAccesoPorIdQueryHandler(contexto, new AlcanceDatosServiceFalso(),
            PoliticaNotaInternaPruebas.Con(Roles.Administrador), new PuertaQuePermite());
        var actual = (await ficha.Handle(new(_contrato), default))!;
        actual.FechaFin.Should().Be(fin);
        actual.Version.Should().NotBe(seguido.Version);
        actual.Vinculado.Should().BeFalse();
        contexto.Entry(seguido).State.Should().Be(EntityState.Unchanged);

        var cartera = new CarteraMemoizada(actual.ClienteEmpresarialId);
        var vincular = new VincularTenantContratistaCommandHandler(new ContratoAccesoRepository(contexto),
            cartera, new PuertaQuePermite(), new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora)), cartera);
        (await vincular.Handle(new(_contrato, actual.Version, CifTec), default)).EsExitoso.Should().BeTrue();

        var vinculado = (await ficha.Handle(new(_contrato), default))!;
        vinculado.Vinculado.Should().BeTrue();
        vinculado.FechaFin.Should().Be(fin);
        vinculado.Notas.Should().Be("Revisión");
    }

    [Theory]
    [InlineData(true, ResultadoVinculoPorCif.YaVinculado)]
    [InlineData(false, ResultadoVinculoPorCif.ConflictoVersion)]
    public async Task La_ficha_ve_el_cambio_externo_y_el_adaptador_descarta_la_version_superada(
        bool vincular, ResultadoVinculoPorCif esperado)
    {
        await using var contexto = ContextoRuntime(_tce.Id);
        var repositorio = new ContratoAccesoRepository(contexto);
        var seguido = (await repositorio.ObtenerConParticipacionesPorIdAsync(_contrato))!;
        var ficha = new ObtenerContratoAccesoPorIdQueryHandler(contexto, new AlcanceDatosServiceFalso(),
            PoliticaNotaInternaPruebas.Con(Roles.Administrador), new PuertaQuePermite());
        var inicial = (await ficha.Handle(new(_contrato), default))!;
        await using var otro = ContextoRuntime(_tce.Id);
        if (vincular)
            (await new VinculoContratoPorCifEnBase(otro, new ActorFijo(_gestora))
                .VincularAsync(_contrato, inicial.Version, CifTec, CarteraVigente)).Should().Be(ResultadoVinculoPorCif.Vinculado);
        else
            await EditarNotasAsync(otro, inicial.Version);

        // Releer antes de invocar el adaptador local: la ficha debe ser fresca aunque EF siga la versión anterior.
        var actual = (await ficha.Handle(new(_contrato), default))!;
        actual.Version.Should().NotBe(inicial.Version);
        actual.Vinculado.Should().Be(vincular);
        var adaptador = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));
        (await adaptador.VincularAsync(_contrato, seguido.Version, CifTec, CarteraVigente)).Should().Be(esperado);
        var releido = (await repositorio.ObtenerConParticipacionesPorIdAsync(_contrato))!;
        releido.Version.Should().Be(actual.Version);
        releido.Participaciones.Single().TenantContratistaId.HasValue.Should().Be(vincular);
    }

    private async Task EditarNotasAsync(CaeManagerDbContext contexto, Guid version)
    {
        var editar = new ActualizarContratoAccesoCommandHandler(new ContratoAccesoRepository(contexto),
            new AlcanceDatosServiceFalso(), contexto, new CurrentUserServiceFalso(_gestora, Roles.Administrador, _tce.Id),
            TimeProvider.System, new PuertaQuePermite(), PoliticaNotaInternaPruebas.Con(Roles.Administrador),
            new TransaccionDeComando(contexto), new InvalidadorAlcanceInerte(), contexto,
            new TenantActualAmbiental { TenantId = _tce.Id });
        (await editar.Handle(new(_contrato, null, CambioNotasContrato.Fijar("Revisión"), version), default))
            .EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Si_se_pierde_la_Asignacion_de_Cartera_durante_el_bloqueo_no_queda_vinculo_ni_auditoria()
    {
        await using var contexto = ContextoRuntime(_tce.Id);
        var contrato = await contexto.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contrato);
        var cartera = new CarteraMemoizada(contrato.ClienteEmpresarialId);
        var handler = new VincularTenantContratistaCommandHandler(new ContratoAccesoRepository(contexto),
            cartera, new PuertaQuePermite(), new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora)), cartera);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var bloqueo = await conexion.BeginTransactionAsync();
        await using (var comando = new NpgsqlCommand(
            """SELECT 1 FROM public."ContratosAcceso" WHERE "Id" = @id FOR UPDATE""", conexion, bloqueo))
        {
            comando.Parameters.AddWithValue("id", _contrato);
            (await comando.ExecuteScalarAsync()).Should().Be(1);
        }

        var intento = handler.Handle(new(_contrato, contrato.Version, CifTec), default);
        await EsperarABloqueoAsync("transactionid", intento);
        cartera.Revocar();
        await bloqueo.CommitAsync();

        (await intento).Error.Should().Be(VinculoTenantContratistaErrores.NoEncontrado);
        (await VersionAsync(_contrato)).Should().Be(contrato.Version);
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
        (await EscalarAsync($"""SELECT "Accion" FROM "RegistrosAuditoria" WHERE "EntidadId" = '{_contrato}'""")).Should().BeNull();
        (await ContarTrazaAsync(_tce.Id)).Should().Be(0);
    }

    private sealed class PuertaQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class CarteraMemoizada(Guid clienteEmpresarialId) : AlcanceDatosServiceFalso(clienteIds: []),
        IAlcanceDatosService, IInvalidadorAlcance
    {
        private IReadOnlyList<Guid>? _memo;
        private volatile bool _revocada;

        Task<IReadOnlyList<Guid>?> IAlcanceDatosService.ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>?>(_memo ??= _revocada ? [] : [clienteEmpresarialId]);

        public void Revocar() => _revocada = true;
        public void Invalidar() => _memo = null;
    }

    [Fact]
    public async Task La_relectura_y_el_adaptador_rechazan_el_contrato_modificado_sin_perder_las_notas_ni_dejar_traza()
    {
        await using var contexto = ContextoRuntime(_tce.Id);
        var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
        var version = contrato.Version;
        contrato.Actualizar(null, CambioNotasContrato.Fijar("Pendiente"), _gestora, DateTime.UtcNow);

        await ComprobarRechazoSinTrazaAsync(contexto, version);
        contexto.Entry(contrato).State.Should().Be(EntityState.Modified);
        contrato.Notas.Should().Be("Pendiente");
    }

    [Fact]
    public async Task La_relectura_y_el_adaptador_rechazan_la_participacion_nueva_sin_perder_el_alta_ni_dejar_traza()
    {
        await using var contexto = ContextoRuntime(_tce.Id);
        // Añadir renueva la versión del contrato. Solo se sigue la participación para aislar su guarda.
        var contrato = await contexto.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contrato);
        var version = contrato.Version;
        var participacion = contrato.AnadirParticipacion(Guid.NewGuid(), contrato.FechaInicio);
        contexto.ParticipacionesContratoAcceso.Add(participacion);

        await ComprobarRechazoSinTrazaAsync(contexto, version);
        contexto.Entry(participacion).State.Should().Be(EntityState.Added);
    }

    private async Task ComprobarRechazoSinTrazaAsync(CaeManagerDbContext contexto, Guid version)
    {
        var repositorio = new ContratoAccesoRepository(contexto);
        var releer = () => repositorio.ReleerPorIdAsync(_contrato);
        var releerConParticipaciones = () => repositorio.ReleerConParticipacionesPorIdAsync(_contrato);
        await releer.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cambios sin guardar*");
        await releerConParticipaciones.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cambios sin guardar*");

        var adaptador = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));
        var vincular = () => adaptador.VincularAsync(_contrato, version, CifTec, CarteraVigente);
        await vincular.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cambios sin guardar*");
        (await ContarTrazaAsync(_tce.Id)).Should().Be(0);
    }

    [Fact]
    public async Task El_adaptador_confirma_el_contador_incluso_sin_coincidencia()
    {
        await using var contexto = ContextoRuntime(_tce.Id);
        var vinculo = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));
        (await vinculo.VincularAsync(_contratoSinTenant, await VersionAsync(_contratoSinTenant), CifSinTenant, CarteraVigente))
            .Should().Be(ResultadoVinculoPorCif.SinCoincidencia);
        (await ContarTrazaAsync(_tce.Id)).Should().Be(1);
    }

    [Fact]
    public async Task El_adaptador_traduce_54000_a_LimiteSuperado_al_agotar_los_cotejos_del_Usuario()
    {
        await AgotarLimiteDeCotejosPorUsuarioAsync();
        var version = await VersionAsync(_contrato);
        await using var contexto = ContextoRuntime(_tce.Id);
        var vinculo = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));

        (await vinculo.VincularAsync(_contrato, version, CifSinTenant, CarteraVigente))
            .Should().Be(ResultadoVinculoPorCif.CifModificado, "el CIF se compara antes de consultar el límite");
        (await vinculo.VincularAsync(_contrato, version, CifTec, CarteraVigente))
            .Should().Be(ResultadoVinculoPorCif.LimiteSuperado);
        await ComprobarReversionAsync(_tce.Id, _contrato, version, AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora);
    }

    [Fact]
    public async Task El_adaptador_traduce_42501_a_Denegado_para_un_Tenant_TCE_sin_linea_Inbound()
    {
        var version = await VersionAsync(_contratoSinLinea);
        await using var contexto = ContextoRuntime(_tceSinLinea.Id);
        var vinculo = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));

        (await vinculo.VincularAsync(_contratoSinLinea, version, CifTec, CarteraVigente))
            .Should().Be(ResultadoVinculoPorCif.Denegado);
        await ComprobarReversionAsync(_tceSinLinea.Id, _contratoSinLinea, version);
    }

    [Fact]
    public async Task El_adaptador_vincula_y_escribe_una_fila_Modificado_del_contrato_con_el_Usuario_firmado()
    {
        var version = await VersionAsync(_contrato);

        await using (var contexto = ContextoRuntime(_tce.Id))
            (await new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora)).VincularAsync(_contrato, version, CifTec, CarteraVigente))
                .Should().Be(ResultadoVinculoPorCif.Vinculado);

        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().Be(_tec.Id.ToString());
        (await EscalarAsync($"""
            SELECT string_agg("EntidadTipo" || '|' || "Accion" || '|' || "UsuarioId"::text || '|' || "ActorRealUsuarioId"::text
                              || '|' || "TipoActor" || '|' || "TenantId"::text, ',')
              FROM "RegistrosAuditoria" WHERE "EntidadId" = '{_contrato}'
            """)).Should().Be($"ContratoAcceso|Modificado|{_gestora}|{_gestora}|Persona|{_tce.Id}",
            "una sola fila, del contrato, con el actor de auditoría, que es el Usuario con el que se firmó el contexto");
        (await EscalarAsync($"""SELECT "UsuarioConsultanteId"::text FROM "ConsultasCifInbound" WHERE "Papel" = 'Consultante'"""))
            .Should().Be(_gestora.ToString(), "la función tomó del contexto firmado el mismo Usuario que firma la auditoría");
        var despues = await EscalarAsync($"""SELECT "DatosDespues" FROM "RegistrosAuditoria" WHERE "EntidadId" = '{_contrato}'""");
        despues.Should().Contain("CifEmpresaContratista").And.NotContain(_tec.Id.ToString(), "DN-1 (b): el Tenant TEC no sale de la base");
    }

    [Fact]
    public async Task Si_PostgreSQL_rechaza_la_auditoria_se_deshace_todo_y_el_contexto_no_la_reinserta()
    {
        var version = await VersionAsync(_contrato);
        await using var contexto = ContextoRuntime(_tce.Id);
        var vinculo = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));
        contexto.SavingChanges += DesbordarAccion;

        var fallo = await FluentActions.Awaiting(() => vinculo.VincularAsync(_contrato, version, CifTec, CarteraVigente))
            .Should().ThrowAsync<DbUpdateException>();
        fallo.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState
            .Should().Be(PostgresErrorCodes.StringDataRightTruncation);

        contexto.SavingChanges -= DesbordarAccion;
        contexto.ChangeTracker.Entries<RegistroAuditoria>().Should().BeEmpty();
        (await contexto.SaveChangesAsync()).Should().Be(0);
        await ComprobarReversionAsync(_tce.Id, _contrato, version);

        void DesbordarAccion(object? remitente, SavingChangesEventArgs argumentos)
        {
            // Accion admite 20 caracteres. Es PostgreSQL quien rechaza el INSERT real.
            contexto.ChangeTracker.Entries<RegistroAuditoria>().Single(e => e.State == EntityState.Added)
                .Property(r => r.Accion).CurrentValue = new string('X', 21);
        }
    }

    [Theory]
    [InlineData("54000")]
    [InlineData("42501")]
    public async Task Un_error_de_auditoria_no_se_traduce_como_respuesta_de_la_funcion(string codigo)
    {
        var version = await VersionAsync(_contrato);
        await using var contexto = ContextoRuntime(_tce.Id);
        var error = new PostgresException("Fallo de auditoría", "ERROR", "ERROR", codigo);
        contexto.SavingChanges += (_, _) => throw error;
        var vinculo = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));

        (await FluentActions.Awaiting(() => vinculo.VincularAsync(_contrato, version, CifTec, CarteraVigente))
            .Should().ThrowAsync<PostgresException>()).Which.Should().BeSameAs(error);
        await ComprobarReversionAsync(_tce.Id, _contrato, version);
    }

    private async Task ComprobarReversionAsync(Guid tenantTceId, Guid contratoId, Guid version, long trazasPrevias = 0)
    {
        await using var lectura = Contexto(tenantTceId);
        var contrato = await lectura.ContratosAcceso.SingleAsync(c => c.Id == contratoId);
        contrato.TenantContratistaId.Should().BeNull();
        contrato.Version.Should().Be(version);
        (await lectura.RegistrosAuditoria.AnyAsync(r => r.EntidadId == contratoId)).Should().BeFalse();
        (await ContarTrazaAsync(tenantTceId)).Should().Be(trazasPrevias);
        await using var consultado = Contexto(_tec.Id);
        (await consultado.ConsultasCifInbound.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Si_se_pierde_la_respuesta_del_commit_el_reintento_conserva_un_solo_cotejo_y_una_modificacion()
    {
        // El primer intento se deshace tras guardar la fila, el segundo confirma sin respuesta y el tercero relee.
        var perdida = new PerdidaDeRespuestaDelCommit(fallarPrimerIntento: true);
        await using var contexto = ContextoRuntime(_tce.Id, perdida: perdida);
        var vinculo = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));
        var version = await VersionAsync(_contrato);

        (await vinculo.VincularAsync(_contrato, version, CifTec, CarteraVigente)).Should().Be(ResultadoVinculoPorCif.YaVinculado);
        perdida.Provocada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(3);
        contexto.ChangeTracker.Entries<RegistroAuditoria>().Should().BeEmpty();
        (await contexto.SaveChangesAsync()).Should().Be(0);
        (await ComprobarVinculoUnicoAsync()).ActorRealUsuarioId.Should().Be(_gestora);
    }

    [Fact]
    public async Task Dos_Gestores_CAE_con_la_misma_version_solo_atribuyen_el_vinculo_a_quien_lo_consigue()
    {
        var version = await VersionAsync(_contrato);
        var otroGestor = Guid.NewGuid();
        await using var primero = ContextoRuntime(_tce.Id);
        await using var segundo = ContextoRuntime(_tce.Id, otroGestor);
        var ganadora = new VinculoContratoPorCifEnBase(primero, new ActorFijo(_gestora));
        var concurrente = new VinculoContratoPorCifEnBase(segundo, new ActorFijo(otroGestor));
        Task<ResultadoVinculoPorCif>? intento = null;
        Guid? transaccionDelGuardado = null;
        primero.SavingChanges += (_, _) => transaccionDelGuardado = primero.Database.CurrentTransaction?.TransactionId;
        Guid? transaccionDelBloqueo = null;

        var resultado = await ganadora.VincularAsync(_contrato, version, CifTec, async _ =>
        {
            transaccionDelBloqueo = primero.Database.CurrentTransaction!.TransactionId;
            intento = concurrente.VincularAsync(_contrato, version, CifTec, CarteraVigente);
            await EsperarABloqueoAsync("transactionid", intento);
            return true;
        });

        resultado.Should().Be(ResultadoVinculoPorCif.Vinculado);
        (await intento!).Should().Be(ResultadoVinculoPorCif.YaVinculado);
        transaccionDelGuardado.Should().Be(transaccionDelBloqueo, "se audita antes de soltar el bloqueo del contrato");
        var fila = await ComprobarVinculoUnicoAsync();
        fila.ActorRealUsuarioId.Should().Be(_gestora);
    }

    [Fact]
    public async Task La_auditoria_confirmada_en_impersonacion_separa_Actor_real_Usuario_simulado_y_Sesion_Privilegiada()
    {
        var actorReal = Guid.NewGuid();
        var sesion = Guid.NewGuid();
        var actor = new ActorFijo(new ActorAuditoria(actorReal, _gestora, TipoViaAcceso.SesionPrivilegiada, sesion));
        await using var contexto = ContextoRuntime(_tce.Id);
        var vinculo = new VinculoContratoPorCifEnBase(contexto, actor);
        contexto.SavingChanges += (_, _) => contexto.Database.CurrentTransaction.Should().NotBeNull();

        (await vinculo.VincularAsync(_contrato, await VersionAsync(_contrato), CifTec, CarteraVigente))
            .Should().Be(ResultadoVinculoPorCif.Vinculado);

        var fila = await ComprobarVinculoUnicoAsync();
        fila.ActorRealUsuarioId.Should().Be(actorReal);
        fila.TipoActor.Should().Be(TipoActorAuditoria.Persona);
        fila.ViaAcceso.Should().Be(TipoViaAccesoAuditoria.SesionPrivilegiada);
        fila.ViaAccesoId.Should().Be(sesion);
        fila.DatosAntes.Should().NotBeNull().And.NotContain(_tec.Id.ToString());
        fila.DatosDespues.Should().Contain("CifEmpresaContratista").And.NotContain(_tec.Id.ToString());
    }

    private async Task<RegistroAuditoria> ComprobarVinculoUnicoAsync()
    {
        await using var lectura = Contexto(_tce.Id);
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contrato)).TenantContratistaId.Should().Be(_tec.Id);
        var fila = await lectura.RegistrosAuditoria.SingleAsync(r => r.EntidadId == _contrato);
        fila.EntidadTipo.Should().Be(nameof(ContratoAcceso));
        fila.Accion.Should().Be("Modificado");
        fila.UsuarioId.Should().Be(_gestora);
        var consulta = await lectura.ConsultasCifInbound.SingleAsync();
        consulta.Papel.Should().Be(PapelConsultaCifInbound.Consultante);
        consulta.UsuarioConsultanteId.Should().Be(_gestora);
        await using var consultado = Contexto(_tec.Id);
        (await consultado.ConsultasCifInbound.SingleAsync()).Papel.Should().Be(PapelConsultaCifInbound.Consultado);
        return fila;
    }

    [Fact]
    public async Task El_adaptador_rechaza_el_vinculo_dentro_de_una_transaccion_antes_de_llamar_a_la_base()
    {
        var version = await VersionAsync(_contrato);
        await using (var contexto = ContextoRuntime(_tce.Id))
        {
            var vinculo = new VinculoContratoPorCifEnBase(contexto, new ActorFijo(_gestora));
            await using (var transaccion = await contexto.Database.BeginTransactionAsync())
            {
                await FluentActions.Awaiting(() => vinculo.VincularAsync(_contrato, version, CifTec, CarteraVigente))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*transacción*");
                await transaccion.RollbackAsync();
            }

            using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                await FluentActions.Awaiting(() => vinculo.VincularAsync(_contrato, version, CifTec, CarteraVigente))
                    .Should().ThrowAsync<InvalidOperationException>("también una transacción ambiental, en la que Npgsql se alista")
                    .WithMessage("*transacción*");
            }

            (await ContarTrazaAsync(_tce.Id)).Should().Be(0, "ninguno de los dos llegó a la función");
            (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
            (await vinculo.VincularAsync(_contrato, version, CifTec, CarteraVigente)).Should().Be(ResultadoVinculoPorCif.Vinculado,
                "control: fuera de la transacción se vincula");
        }

        (await ContarTrazaAsync(_tce.Id)).Should().Be(1, "la traza del vínculo admitido queda confirmada: nadie la deshace con un ROLLBACK");
    }

    [Fact]
    public async Task El_adaptador_de_elegibilidad_da_true_con_la_referencia_elegible_y_false_si_la_funcion_lo_niega()
    {
        await VincularComoPropietarioAsync(_contrato);
        await VincularComoPropietarioAsync(_contratoSinLinea);

        await using (var contexto = ContextoRuntime(_tce.Id))
            (await new TenantTecDeReferenciaElegibleEnBase(contexto).EsElegibleAsync(_contrato)).Should().BeTrue();
        await using (var sinLinea = ContextoRuntime(_tceSinLinea.Id))
            (await new TenantTecDeReferenciaElegibleEnBase(sinLinea).EsElegibleAsync(_contratoSinLinea)).Should().BeFalse(
                "la función lo niega con 42501 (sin línea Inbound): el atajo no vincula");
    }

    [Fact]
    public async Task El_adaptador_de_elegibilidad_no_se_traga_el_permiso_denegado_sobre_la_funcion()
    {
        await VincularComoPropietarioAsync(_contrato);
        // Base de datos propia de este test: el REVOKE no afecta a ningún otro.
        await EjecutarComoPropietarioAsync(
            "REVOKE EXECUTE ON FUNCTION public.app_inbound_tenant_tec_elegible_para_contrato(uuid) FROM cae_app_runtime;");

        await using var contexto = ContextoRuntime(_tce.Id);
        var llamada = () => new TenantTecDeReferenciaElegibleEnBase(contexto).EsElegibleAsync(_contrato);

        (await llamada.Should().ThrowAsync<PostgresException>("un despliegue sin el EXECUTE no puede pasar por «no elegible»"))
            .Which.SqlState.Should().Be("42501");
    }

    private CaeManagerDbContext ContextoRuntime(Guid tenantId, Guid? usuarioId = null, PerdidaDeRespuestaDelCommit? perdida = null)
    {
        var usuarioActual = new CurrentUserServiceFalso(usuarioId ?? _gestora, Roles.Administrador, tenantOrigenId: tenantId);
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena), n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null)
                    n.EnableRetryOnFailure(maxRetryCount: 2);
            })
            .AddInterceptors(
                new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        if (perdida is not null)
            opciones.AddInterceptors(perdida);
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public ActorFijo(Guid usuario) : this(ActorAuditoria.Normal(usuario)) { }

        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
