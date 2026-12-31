using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// DECISION_LOG 2026-12-06, «Solo vigentes»: el atajo «vincular como en el contrato» (<see cref="VincularComoEnContratoCommandHandler"/>)
/// bajo <c>cae_app_runtime</c> con contexto firmado, con su adaptador real (<see cref="BloqueoEmpresaContratistaDelAtajoEnBase"/>),
/// el repositorio y la consulta de EF. Solo copia el Tenant TEC de una referencia vinculada y no finalizada, y la lee con la
/// Empresa contratista bloqueada con FOR SHARE, que espera al FOR UPDATE del cambio de CIF (<see cref="UsoCifEmpresaContratistaEnBase"/>).
/// <para>
/// La elegibilidad del Tenant TEC de la referencia es aquí un doble que admite: el Tenant TEC es un identificador sin Tenant
/// detrás. La función <c>app_inbound_tenant_tec_elegible_para_contrato</c> la mide <c>VinculoContratoPorCifBajoRuntimeTests</c>.
/// </para>
/// </summary>
public class AtajoVinculoSoloVigentesBajoRuntimeTests : IAsyncLifetime
{
    private const string CifCorregido = "B12345674";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _propietario = new("Tenant propietario de los contratos");
    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _tenantTecDeLaReferencia = Guid.NewGuid();
    private Guid _empresaContratista;
    private Guid _referencia;
    private Guid _contrato;
    private Guid _versionContrato;

    public async Task InitializeAsync()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using var contexto = Contexto(_propietario.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.Add(_propietario);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        contexto.Users.Add(new ApplicationUser
        {
            Id = _administrador,
            TenantId = _propietario.Id,
            UserName = $"{_administrador:N}@caemanager.local",
            NormalizedUserName = $"{_administrador:N}@CAEMANAGER.LOCAL",
            Email = $"{_administrador:N}@caemanager.local",
            NormalizedEmail = $"{_administrador:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Administrador",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _administrador, RoleId = roles[Roles.Administrador] });
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var contratista = new Empresa("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del Cliente empresarial");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();

        var referencia = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-30), null, null);
        referencia.VincularTenantContratista(_tenantTecDeLaReferencia);
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), null, null);
        contexto.ContratosAcceso.AddRange(referencia, contrato);
        await contexto.SaveChangesAsync();
        _empresaContratista = contratista.Id;
        _referencia = referencia.Id;
        _contrato = contrato.Id;
        _versionContrato = contrato.Version;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task La_lista_del_Centro_y_el_dialogo_de_vinculo_releen_el_fin_editado_en_otro_contexto()
    {
        await using var pantalla = Contexto(_propietario.Id, _administrador);
        var cartera = new AlcanceDatosServiceFalso();
        var puerta = new AutorizacionInboundQuePermite();
        var lista = new ObtenerContratosAccesoQueryHandler(pantalla, cartera, PoliticaNotaInternaPruebas.Con(Roles.Administrador), puerta,
            RecuentoAsignacionesPruebas.Para(_propietario.Id, _administrador));
        var dialogo = new ObtenerContratosReferenciaVinculoQueryHandler(pantalla, cartera, puerta);
        var inicial = (await dialogo.Handle(new(_contrato), default))!;
        inicial.FechaFin.Should().BeNull();
        var consulta = new ObtenerContratosAccesoQuery(inicial.CentroId);
        (await lista.Handle(consulta, default)).Single(c => c.Id == _referencia).FechaFin.Should().BeNull();

        await using var edicion = Contexto(_propietario.Id, _administrador);
        var referencia = (await new ContratoAccesoRepository(edicion).ObtenerConParticipacionesPorIdAsync(_referencia))!;
        var fin = DiaDeNegocio.Hoy().AddDays(30);
        referencia.Actualizar(fin, CambioNotasContrato.Conservar, _administrador, DateTime.UtcNow);
        await edicion.SaveChangesAsync();

        (await lista.Handle(consulta, default)).Single(c => c.Id == _referencia).FechaFin.Should().Be(fin);
        (await dialogo.Handle(new(_contrato), default))!.FechaFin.Should().Be(fin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tras_editar_notas_y_cambiar_otro_contexto_el_fin_se_puede_editar_o_vincular_con_la_version_de_la_ficha(bool vincular)
    {
        await using var pantalla = Contexto(_propietario.Id, _administrador);
        var cartera = new AlcanceDatosServiceFalso();
        var permiso = new AutorizacionInboundQuePermite();
        var politica = PoliticaNotaInternaPruebas.Con(Roles.Administrador);
        var editar = new ActualizarContratoAccesoCommandHandler(new ContratoAccesoRepository(pantalla), cartera, pantalla,
            new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id), TimeProvider.System,
            permiso, politica, new TransaccionDeComando(pantalla), new InvalidadorAlcanceInerte(), pantalla,
            new TenantActualAmbiental { TenantId = _propietario.Id });
        (await editar.Handle(new(_contrato, null, CambioNotasContrato.Fijar("Revisión"), _versionContrato), default))
            .EsExitoso.Should().BeTrue();
        var seguido = pantalla.ContratosAcceso.Local.Single(c => c.Id == _contrato);

        var fin = DiaDeNegocio.Hoy().AddDays(30);
        await using (var otro = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await otro.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            contrato.Actualizar(fin, CambioNotasContrato.Conservar, _administrador, DateTime.UtcNow);
            await otro.SaveChangesAsync();
        }

        var ficha = new ObtenerContratoAccesoPorIdQueryHandler(pantalla, cartera, politica, permiso);
        var actual = (await ficha.Handle(new(_contrato), default))!;
        actual.FechaFin.Should().Be(fin);
        actual.Version.Should().NotBe(seguido.Version);
        pantalla.Entry(seguido).State.Should().Be(EntityState.Unchanged);

        var resultado = vincular
            ? await Atajo(pantalla).Handle(new(_contrato, actual.Version, "B10380194"), default)
            : await editar.Handle(new(_contrato, actual.FechaFin, CambioNotasContrato.Fijar("Revisado"), actual.Version), default);

        resultado.EsExitoso.Should().BeTrue();
        var guardado = (await ficha.Handle(new(_contrato), default))!;
        guardado.FechaFin.Should().Be(fin);
        guardado.Notas.Should().Be(vincular ? "Revisión" : "Revisado");
        guardado.Vinculado.Should().Be(vincular);
    }

    [Fact]
    public async Task Control_con_la_referencia_vigente_el_atajo_copia_su_Tenant_TEC()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        var resultado = await Atajo(contexto).Handle(new VincularComoEnContratoCommand(_contrato, _versionContrato, "B10380194"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await TenantTecDelContratoAsync()).Should().Be(_tenantTecDeLaReferencia);
        (await contexto.EventosBandejaSalida.CountAsync(e => e.AgregadoId == _contrato
            && e.Tipo == RecalcularCumplimientoInbound.TipoEstable)).Should().Be(1);
    }

    /// <summary>
    /// R3-02 en el atajo (extensión de la coordinación del 2026-12-11 de la decisión de Chris sobre el CIF), bajo <c>cae_app_runtime</c>: con la referencia vigente del control de
    /// arriba, el atajo no vincula el contrato si está Finalizado. Se finaliza en dominio y se guarda con la identidad
    /// propietaria, como en <c>InitializeAsync</c>.
    /// </summary>
    [Fact]
    public async Task Con_el_contrato_Finalizado_el_atajo_no_lo_vincula()
    {
        await using (var propietario = Contexto(_propietario.Id))
        {
            var hoy = DiaDeNegocio.Hoy();
            var cerrado = await propietario.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
            cerrado.Finalizar(hoy, hoy);
            await propietario.SaveChangesAsync();
        }

        await using var contexto = Contexto(_propietario.Id, _administrador);
        var resultado = await Atajo(contexto).Handle(new VincularComoEnContratoCommand(_contrato, _versionContrato, "B10380194"), CancellationToken.None);

        resultado.Error.Should().Be(VinculoTenantContratistaErrores.ContratoCerrado);
        (await TenantTecDelContratoAsync()).Should().BeNull();
    }

    /// <summary>
    /// R3-02 en la base (ronda 1 de Codex): la ranura anterior no tiene la guarda <c>EstaAbierto</c> del atajo. Se simula
    /// su camino EF bajo <c>cae_app_runtime</c>: el contrato Finalizado se lee, se vincula en dominio y se guarda sin pasar
    /// por el handler. <c>TR_ContratosAcceso_VinculoSoloAbierto</c> lo rechaza con 23514 y no queda vínculo.
    /// </summary>
    [Fact]
    public async Task Sin_la_guarda_del_handler_la_base_no_deja_guardar_por_EF_el_vinculo_de_un_contrato_Finalizado()
    {
        await using (var propietario = Contexto(_propietario.Id))
        {
            var hoy = DiaDeNegocio.Hoy();
            (await propietario.ContratosAcceso.SingleAsync(c => c.Id == _contrato)).Finalizar(hoy, hoy);
            await propietario.SaveChangesAsync();
        }

        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var contrato = await new ContratoAccesoRepository(contexto).ObtenerPorIdAsync(_contrato, CancellationToken.None);
        contrato!.VincularTenantContratista(_tenantTecDeLaReferencia);

        var guardar = () => contexto.SaveChangesAsync();

        var error = (await guardar.Should().ThrowAsync<DbUpdateException>()).Which.InnerException.Should().BeOfType<PostgresException>().Subject;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be("TR_ContratosAcceso_VinculoSoloAbierto");
        (await TenantTecDelContratoAsync()).Should().BeNull();
    }

    /// <summary>
    /// El disparador de R3-02 frente a un <c>UPDATE</c> directo, con la identidad propietaria (no depende del rol): un
    /// contrato Finalizado, Cancelado o Suspendido con cierre real no recibe su primer vínculo; el Activo sí (control).
    /// </summary>
    [Theory]
    [InlineData("Finalizado", """ "Estado" = 'Finalizado', "FechaCierreReal" = @hoy """, false)]
    [InlineData("Cancelado", """ "Estado" = 'Cancelado' """, false)]
    [InlineData("SuspendidoFinalizado", """ "Estado" = 'Suspendido', "FechaCierreReal" = @hoy """, false)]
    [InlineData("Activo", """ "Estado" = 'Activo' """, true)]
    public async Task Un_UPDATE_directo_no_vincula_un_contrato_cerrado(string caso, string cerrar, bool vincula)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using (var preparar = new NpgsqlCommand($"""UPDATE public."ContratosAcceso" SET {cerrar} WHERE "Id" = @id""", conexion))
        {
            preparar.Parameters.AddWithValue("id", _contrato);
            preparar.Parameters.AddWithValue("hoy", DiaDeNegocio.Hoy());
            (await preparar.ExecuteNonQueryAsync()).Should().Be(1, caso);
        }

        await using var vincular = new NpgsqlCommand(
            """UPDATE public."ContratosAcceso" SET "TenantContratistaId" = @tec WHERE "Id" = @id""", conexion);
        vincular.Parameters.AddWithValue("tec", _tenantTecDeLaReferencia);
        vincular.Parameters.AddWithValue("id", _contrato);
        var ejecutar = () => vincular.ExecuteNonQueryAsync();

        if (vincula)
        {
            (await ejecutar()).Should().Be(1);
            (await TenantTecDelContratoAsync()).Should().Be(_tenantTecDeLaReferencia);
            return;
        }

        var error = (await ejecutar.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation, caso);
        error.ConstraintName.Should().Be("TR_ContratosAcceso_VinculoSoloAbierto");
        (await TenantTecDelContratoAsync()).Should().BeNull();
    }

    /// <summary>
    /// El caso del defecto: la referencia termina, el CIF de la Empresa contratista se corrige (ya nada lo bloquea) y el atajo
    /// sobre el otro contrato no vincula con el Tenant TEC de antes de la corrección. La pantalla tampoco lo ofrece.
    /// </summary>
    [Fact]
    public async Task Con_la_referencia_finalizada_y_el_CIF_corregido_el_atajo_no_vincula_con_el_Tenant_TEC_anterior()
    {
        await using (var propietario = Contexto(_propietario.Id))
        {
            var referencia = await propietario.ContratosAcceso.SingleAsync(c => c.Id == _referencia);
            referencia.Finalizar(DiaDeNegocio.Hoy().AddDays(-1));
            await propietario.SaveChangesAsync();
        }
        await using (var edicion = Contexto(_propietario.Id, _administrador))
        {
            var cambio = await new UsoCifEmpresaContratistaEnBase(edicion).EjecutarConContratosBloqueadosAsync(_empresaContratista, async (bloqueado, ct) =>
            {
                bloqueado.Should().BeFalse("la única referencia vinculada está finalizada: la guarda del CIF lo deja corregir");
                await CorregirCifAsync(edicion, ct);
                return Result.Exito();
            });
            cambio.EsExitoso.Should().BeTrue();
        }

        await using var contexto = Contexto(_propietario.Id, _administrador);
        var enPantalla = await new ObtenerContratosReferenciaVinculoQueryHandler(contexto, new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratosReferenciaVinculoQuery(_contrato), CancellationToken.None);
        var resultado = await Atajo(contexto).Handle(new VincularComoEnContratoCommand(_contrato, _versionContrato, "B10380194"), CancellationToken.None);

        enPantalla.Should().BeNull("sin referencia vigente la pantalla no ofrece el atajo");
        resultado.Error.Should().Be(VincularComoEnContratoCommandHandler.SinReferencia);
        (await TenantTecDelContratoAsync()).Should().BeNull("hay que buscar por el CIF corregido");

        // Si hay otra referencia cuando se pulsa el atajo, su vigencia por sí sola ya no protege el CIF visto.
        var contrato = await contexto.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contrato);
        var nueva = ContratoAcceso.Crear(contrato.ClienteEmpresarialId, contrato.CentroId, _empresaContratista,
            DiaDeNegocio.Hoy().AddDays(-2), null, null);
        var otroTenant = Guid.NewGuid();
        nueva.VincularTenantContratista(otroTenant);
        contexto.ContratosAcceso.Add(nueva);
        await contexto.SaveChangesAsync();

        var desactualizado = await Atajo(contexto).Handle(new(_contrato, _versionContrato, "B10380194"), default);
        desactualizado.Error.Should().Be(VinculoTenantContratistaErrores.CifModificado);
        (await TenantTecDelContratoAsync()).Should().BeNull();

        (await Atajo(contexto).Handle(new(_contrato, _versionContrato, CifCorregido), default)).EsExitoso.Should().BeTrue();
        (await TenantTecDelContratoAsync()).Should().Be(otroTenant);
    }

    /// <summary>
    /// Concurrencia: una transacción con los bloqueos del cambio de CIF (FOR UPDATE de la Empresa) finaliza la referencia y
    /// corrige el CIF sin confirmar. El atajo que llega entonces espera a su COMMIT en el FOR SHARE de la Empresa (lo ve
    /// <c>pg_locks</c>). Sin otra referencia, detecta la finalización. Si otra la sustituye, solo comparar el CIF después
    /// de la espera evita que el atajo copie la cuenta nueva con el CIF anterior confirmado.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_atajo_espera_al_FOR_UPDATE_de_un_cambio_de_CIF_en_curso_y_despues_no_vincula(bool conNuevaReferencia)
    {
        await using var edicion = Contexto(_propietario.Id, _administrador);
        await using var transaccion = await edicion.Database.BeginTransactionAsync();
        var otroTenant = Guid.NewGuid();
        var cambio = await new UsoCifEmpresaContratistaEnBase(edicion).EjecutarConContratosBloqueadosAsync(_empresaContratista, async (_, ct) =>
        {
            var referencia = await edicion.ContratosAcceso.SingleAsync(c => c.Id == _referencia, ct);
            referencia.Finalizar(DiaDeNegocio.Hoy().AddDays(-1));
            await CorregirCifAsync(edicion, ct);
            if (conNuevaReferencia)
            {
                var nueva = ContratoAcceso.Crear(referencia.ClienteEmpresarialId, referencia.CentroId, _empresaContratista,
                    DiaDeNegocio.Hoy().AddDays(-2), null, null);
                nueva.VincularTenantContratista(otroTenant);
                edicion.ContratosAcceso.Add(nueva);
                await edicion.SaveChangesAsync(ct);
            }
            return Result.Exito();
        });
        cambio.EsExitoso.Should().BeTrue();

        await using var contexto = Contexto(_propietario.Id, _administrador);
        await contexto.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)contexto.Database.GetDbConnection()).ProcessID;
        var atajo = Atajo(contexto).Handle(new VincularComoEnContratoCommand(_contrato, _versionContrato, "B10380194"), CancellationToken.None);
        await EsperarAQueEspereAOtraTransaccionAsync((NpgsqlConnection)edicion.Database.GetDbConnection(), pid, atajo);
        await transaccion.CommitAsync();

        (await atajo.WaitAsync(TimeSpan.FromSeconds(30))).Error.Should().Be(conNuevaReferencia
            ? VinculoTenantContratistaErrores.CifModificado : VincularComoEnContratoCommandHandler.SinReferencia);
        (await TenantTecDelContratoAsync()).Should().BeNull();

        if (conNuevaReferencia)
        {
            (await Atajo(contexto).Handle(new(_contrato, _versionContrato, CifCorregido), default)).EsExitoso.Should().BeTrue();
            (await TenantTecDelContratoAsync()).Should().Be(otroTenant);
        }
    }

    private async Task CorregirCifAsync(CaeManagerDbContext contexto, CancellationToken ct)
    {
        var empresa = await contexto.Empresas.SingleAsync(e => e.Id == _empresaContratista, ct);
        empresa.Actualizar(empresa.RazonSocial, CifCorregido, empresa.Cnae, empresa.ConvenioAplicable, empresa.EsActividadAnexoI);
        await contexto.SaveChangesAsync(ct);
    }

    /// <summary>
    /// El otro sentido: el FOR SHARE del atajo dura hasta su COMMIT. El atajo toma la Empresa, lee la referencia vigente y se
    /// detiene antes de escribir (en la elegibilidad, que va justo antes del UPDATE). Mientras, otra transacción finaliza la
    /// referencia y confirma, y un cambio de CIF llega con su adaptador real: espera en el FOR UPDATE de la Empresa (lo ve
    /// <c>pg_locks</c>). Al soltar el atajo, vincula y confirma; la guarda del CIF lee después, ve el contrato recién vinculado
    /// (la referencia ya no cuenta) y recibe <c>bloqueado == true</c>, así que el CIF no cambia.
    /// <para>
    /// Si el bloqueo del atajo se tomara fuera de una transacción (en autocommit), se soltaría al momento: el cambio de CIF no
    /// esperaría, vería la referencia finalizada y el contrato sin vincular, recibiría <c>bloqueado == false</c> y corregiría
    /// el CIF, y el atajo vincularía después con el Tenant TEC del CIF anterior.
    /// </para>
    /// </summary>
    [Fact]
    public async Task El_cambio_de_CIF_espera_al_COMMIT_del_atajo_y_la_guarda_ve_el_contrato_que_vinculo()
    {
        var cifOriginal = await CifDeLaEmpresaContratistaAsync();
        cifOriginal.Should().NotBeNullOrEmpty();
        var elegibilidad = new ElegibilidadQueSeDetiene();
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var atajo = Atajo(contexto, elegibilidad).Handle(new VincularComoEnContratoCommand(_contrato, _versionContrato, "B10380194"), CancellationToken.None);
        await using var edicion = Contexto(_propietario.Id, _administrador);
        bool? bloqueadoRecibido = null;
        Task<Result> cambio;
        try
        {
            await elegibilidad.Detenida.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await using (var propietario = Contexto(_propietario.Id))
            {
                var referencia = await propietario.ContratosAcceso.SingleAsync(c => c.Id == _referencia);
                referencia.Finalizar(DiaDeNegocio.Hoy().AddDays(-1));
                await propietario.SaveChangesAsync();
            }

            await edicion.Database.OpenConnectionAsync();
            var pid = ((NpgsqlConnection)edicion.Database.GetDbConnection()).ProcessID;
            cambio = new UsoCifEmpresaContratistaEnBase(edicion).EjecutarConContratosBloqueadosAsync(_empresaContratista, async (bloqueado, ct) =>
            {
                bloqueadoRecibido = bloqueado;
                if (!bloqueado)
                    await CorregirCifAsync(edicion, ct);
                return Result.Exito();
            });
            await using var observadora = new NpgsqlConnection(_cadena);
            await observadora.OpenAsync();
            await EsperarAQueEspereAOtraTransaccionAsync(observadora, pid, cambio);
        }
        finally
        {
            // Pase lo que pase, el atajo no se queda con la transacción abierta y la base de la prueba se puede borrar.
            elegibilidad.Soltar.TrySetResult();
        }

        (await atajo.WaitAsync(TimeSpan.FromSeconds(30))).EsExitoso.Should().BeTrue("leyó la referencia vigente con la Empresa bloqueada");
        (await cambio.WaitAsync(TimeSpan.FromSeconds(30))).EsExitoso.Should().BeTrue();
        bloqueadoRecibido.Should().BeTrue("la guarda lee después del COMMIT del atajo y ve el contrato que vinculó");
        (await TenantTecDelContratoAsync()).Should().Be(_tenantTecDeLaReferencia);
        (await CifDeLaEmpresaContratistaAsync()).Should().Be(cifOriginal, "el Tenant TEC copiado corresponde a este CIF");
    }

    private static VincularComoEnContratoCommandHandler Atajo(CaeManagerDbContext contexto, ITenantTecDeReferenciaElegible? elegibilidad = null) =>
        new(new ContratoAccesoRepository(contexto), contexto, new AlcanceDatosServiceFalso(), contexto, new AutorizacionInboundQuePermite(),
            elegibilidad ?? new ElegibilidadQueAdmite(), new BloqueoEmpresaContratistaDelAtajoEnBase(contexto), new InvalidadorAlcanceInerte());

    private async Task<string?> CifDeLaEmpresaContratistaAsync()
    {
        await using var propietario = Contexto(_propietario.Id);
        return await propietario.Empresas.Where(e => e.Id == _empresaContratista).Select(e => e.Cif).SingleAsync();
    }

    private async Task<Guid?> TenantTecDelContratoAsync()
    {
        await using var propietario = Contexto(_propietario.Id);
        return await propietario.ContratosAcceso.Where(c => c.Id == _contrato).Select(c => c.TenantContratistaId).SingleAsync();
    }

    private static async Task EsperarAQueEspereAOtraTransaccionAsync(NpgsqlConnection observadora, int pid, Task esperando)
    {
        // Sondeo del catálogo, no un tiempo fijo: termina en cuanto la conexión espera a que la otra transacción confirme.
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (esperando.IsCompleted)
            {
                await esperando; // propaga el error, si lo hubo
                throw new InvalidOperationException("Terminó sin esperar a la otra transacción: no la bloqueaba.");
            }
            await using (var espera = new NpgsqlCommand(
                             $"SELECT count(*) FROM pg_locks WHERE locktype = 'transactionid' AND NOT granted AND pid = {pid}", observadora))
                if ((long)(await espera.ExecuteScalarAsync())! >= 1)
                    return;
            DateTime.UtcNow.Should().BeBefore(limite, "la conexión no llegó a esperar a la otra transacción");
            await Task.Delay(20);
        }
    }

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuario is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                new CurrentUserServiceFalso(usuario.Value, Roles.Administrador, tenantOrigenId: tenantId), BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class ElegibilidadQueAdmite : ITenantTecDeReferenciaElegible
    {
        public Task<bool> EsElegibleAsync(Guid contratoReferenciaId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    /// <summary>Admite, pero antes avisa y espera: detiene el atajo con la Empresa bloqueada y la referencia ya leída.</summary>
    private sealed class ElegibilidadQueSeDetiene : ITenantTecDeReferenciaElegible
    {
        public TaskCompletionSource Detenida { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Soltar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> EsElegibleAsync(Guid contratoReferenciaId, CancellationToken cancellationToken = default)
        {
            Detenida.TrySetResult();
            await Soltar.Task;
            return true;
        }
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
