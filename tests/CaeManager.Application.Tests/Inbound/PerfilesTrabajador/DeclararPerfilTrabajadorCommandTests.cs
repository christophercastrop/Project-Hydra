using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Inbound.PerfilesTrabajador.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tests.Inbound.PerfilesTrabajador;

public class DeclararPerfilTrabajadorCommandTests
{
    private readonly Guid _tenantTec = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private readonly Repositorio _repositorio;
    private readonly UnitOfWorkFalso _guardado = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();

    public DeclararPerfilTrabajadorCommandTests() => _repositorio = new(_reloj);

    [Fact]
    public async Task La_ficha_edita_la_ultima_version_sin_leer_el_convenio_y_distingue_el_relevo_de_manana()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var usuario = Usuario(PapelActivo.TenantDeOrigen);
        var escritor = Handler(usuario, new());
        var lector = new ObtenerPerfilTrabajadorQueryHandler(escritor, usuario,
            new AlcanceDatosServiceFalso(), _repositorio, _reloj);
        var consulta = new ObtenerPerfilTrabajadorQuery(_trabajador);
        var ct = CancellationToken.None;
        (await lector.Handle(consulta, ct)).Should().Be(new PerfilTrabajadorDto(null, null, true));
        (await escritor.Handle(Solicitud(), ct)).EsExitoso.Should().BeTrue();
        var hoy = (await lector.Handle(consulta, ct))!.Vigente!;
        hoy.CodigoPuesto.Should().Be("montador");
        typeof(DeclaracionPerfilTrabajador).GetProperty("CodigoConvenio").Should().BeNull();

        var cambio = Solicitud() with { Version = hoy.Version, CodigoPuesto = "soldador", CodigoConvenio = null };
        (await escritor.Handle(cambio, ct)).EsExitoso.Should().BeTrue();
        _repositorio.Perfil!.CodigoConvenio.Should().Be(Solicitud().CodigoConvenio);
        var ficha = (await lector.Handle(consulta, ct))!;
        ficha.Vigente!.Version.Should().Be(hoy.Version);
        ficha.Proxima!.CodigoPuesto.Should().Be("soldador");
        (await escritor.Handle(cambio, ct)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        var correccion = cambio with { Version = ficha.Proxima.Version, CodigoConvenio = "98765432101234" };
        (await escritor.Handle(correccion, ct)).EsExitoso.Should().BeTrue();
        _repositorio.Perfil!.CodigoConvenio.Should().Be(correccion.CodigoConvenio);

        _reloj.Ahora = _reloj.Ahora.AddDays(1);
        var siguiente = (await lector.Handle(consulta, ct))!;
        siguiente.Vigente!.CodigoPuesto.Should().Be("soldador");
        siguiente.Proxima.Should().BeNull();
    }

    [Fact]
    public async Task El_alta_de_pantalla_no_pisa_la_declaracion_confirmada_mientras_esperaba_el_cerrojo()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        var otra = PerfilTrabajador.Declarar(_trabajador, "soldador", [], [], "98765432101234", Hoy);
        _repositorio.AlBloquear = () => _repositorio.Agregar(otra);

        var resultado = await handler.Handle(Solicitud() with { ExigirSinPerfil = true }, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _repositorio.Perfil.Should().BeSameAs(otra);
        _repositorio.Altas.Should().Be(1);
        _guardado.VecesGuardado.Should().Be(0);
        _senalizador.Senalados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reintentar_el_alta_de_pantalla_tras_perder_la_respuesta_es_conflicto_sin_duplicar_la_senal(bool interno)
    {
        var datos = await BaseConVersionesPreviasAsync(0);
        var handler = HandlerCon(datos);
        var alta = Solicitud() with { ExigirSinPerfil = true };
        if (interno)
            datos.Fallo = FalloDelCommit.RespuestaPerdida;
        else
            (await handler.Handle(alta, CancellationToken.None)).EsExitoso.Should().BeTrue();

        var resultado = await handler.Handle(alta, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        datos.Confirmadas.Should().ContainSingle().Which.VigenteDesde.Should().Be(Hoy);
        _senalizador.Senalados.Should().Equal(_trabajador);
    }

    [Fact]
    public async Task Sin_version_no_se_puede_omitir_el_convenio_ni_reutilizar_uno_existente()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var escritor = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        var sinConvenio = Solicitud() with { CodigoConvenio = null };
        new DeclararPerfilTrabajadorCommandValidator().Validate(sinConvenio).IsValid.Should().BeFalse();
        (await escritor.Handle(sinConvenio, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await escritor.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await escritor.Handle(sinConvenio, CancellationToken.None)).EsFallido.Should().BeTrue();
        _repositorio.Altas.Should().Be(1);
    }

    [Fact]
    public async Task Sin_capacidad_solo_se_lee_el_Trabajador_visible_del_Tenant_propietario()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        (await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        var usuario = Usuario(PapelActivo.TenantDeOrigen, "Consulta");
        var ajeno = Guid.NewGuid();
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [_trabajador, ajeno]);
        var permiso = Handler(usuario, cartera);
        var lector = new ObtenerPerfilTrabajadorQueryHandler(permiso, usuario, cartera, _repositorio, _reloj);
        var ficha = await lector.Handle(new(_trabajador), CancellationToken.None);
        ficha!.PuedeDeclarar.Should().BeFalse();
        ficha.Vigente!.CodigoPuesto.Should().Be("montador");
        (await lector.Handle(new(ajeno), CancellationToken.None)).Should().BeNull();
        var portal = new ObtenerPerfilTrabajadorQueryHandler(permiso, usuario,
            new AlcanceDatosServiceFalso(ladoDeGestion: false), _repositorio, _reloj);
        (await portal.Handle(new(_trabajador), CancellationToken.None)).Should().BeNull();
        _repositorio.TrabajadorDelTenant = Guid.NewGuid();
        (await lector.Handle(new(_repositorio.TrabajadorDelTenant), CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Declara_y_actualiza_como_Administrador_del_Tenant_TEC_o_del_Operador_CAE_externo_con_cartera(bool externo)
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var usuario = Usuario(externo ? PapelActivo.Outbound : PapelActivo.TenantDeOrigen);
        var handler = Handler(usuario, new());
        var solicitud = Solicitud();

        var alta = await handler.Handle(solicitud, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        var perfil = _repositorio.Perfil!;
        alta.Valor.Should().Be(perfil.Id);
        perfil.TrabajadorId.Should().Be(_trabajador);
        perfil.VigenteDesde.Should().Be(Hoy, "la primera declaración vale desde hoy");
        perfil.CodigoPuesto.Should().Be("montador");
        perfil.CodigosActividades.Should().Equal("soldadura");
        perfil.CodigosRiesgos.Should().Equal("polvo");
        perfil.CodigoConvenio.Should().Be("01234567890123");

        var cambio = await handler.Handle(solicitud with { CodigoPuesto = "soldador", Version = perfil.Version }, CancellationToken.None);
        cambio.EsExitoso.Should().BeTrue();
        var manana = _repositorio.Perfil!;
        cambio.Valor.Should().Be(manana.Id).And.NotBe(alta.Valor);
        manana.VigenteDesde.Should().Be(Hoy.AddDays(1), "P-6: un cambio vale desde mañana");
        manana.CodigoPuesto.Should().Be("soldador");
        perfil.CodigoPuesto.Should().Be("montador", "D-1: la versión vigente hoy no cambia");
        _repositorio.Altas.Should().Be(2);
        _guardado.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task Dos_cambios_el_mismo_dia_sustituyen_la_version_de_manana_y_al_dia_siguiente_se_abre_otra()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var hoy = _repositorio.Perfil!;
        (await handler.Handle(Solicitud() with { CodigoPuesto = "soldador", Version = hoy.Version }, CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        var manana = _repositorio.Perfil!;

        // Mata: dar de alta otra versión de mañana o comparar la Version con la de hoy en vez de con la última.
        var segundo = await handler.Handle(Solicitud() with { CodigoPuesto = "electricista", Version = manana.Version }, CancellationToken.None);

        segundo.Valor.Should().Be(manana.Id);
        _repositorio.Altas.Should().Be(2);
        manana.CodigoPuesto.Should().Be("electricista");
        hoy.CodigoPuesto.Should().Be("montador");
        (await handler.Handle(Solicitud() with { CodigoPuesto = "gruista", Version = hoy.Version }, CancellationToken.None))
            .Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto, "quien edita ve la última versión, la de mañana");

        _reloj.Ahora = _reloj.Ahora.AddDays(1);
        (await handler.Handle(Solicitud() with { CodigoPuesto = "gruista", Version = manana.Version }, CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        _repositorio.Perfil!.VigenteDesde.Should().Be(Hoy.AddDays(2));
        manana.CodigoPuesto.Should().Be("electricista", "ese día ya es el de hoy y no cambia");
        _repositorio.Altas.Should().Be(3);
    }

    [Fact]
    public async Task Consulta_la_cartera_del_Administrador_efectivo_aunque_tenga_acceso_total()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var cartera = new AlcanceCarteraRegistrado();
        var handler = Handler(Usuario(PapelActivo.Outbound), cartera);

        var resultado = await handler.Handle(Solicitud(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        cartera.ConsultasDeTrabajadores.Should().Be(2);
    }

    [Fact]
    public async Task Perder_la_cartera_durante_la_espera_impide_declarar_y_senalar()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var cartera = new AlcanceCarteraRegistrado();
        _repositorio.AlBloquear = () => cartera.Retirada = true;
        var resultado = await Handler(Usuario(PapelActivo.Outbound), cartera).Handle(Solicitud(), CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        _guardado.VecesGuardado.Should().Be(0);
        _senalizador.Senalados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tras_perder_la_capacidad_solo_se_recupera_una_escritura_ya_confirmada(bool confirmado)
    {
        var puerta = new ParticipanteTecConcedido();
        var datos = new BaseConReintentos(_trabajador, _reloj)
        {
            Fallo = confirmado ? FalloDelCommit.RespuestaPerdida : FalloDelCommit.SinConfirmar,
            EntreIntentos = () =>
            {
                puerta.Revocada = true;
                return Task.CompletedTask;
            }
        };
        var resultado = await HandlerCon(datos, puerta).Handle(Solicitud(), CancellationToken.None);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        datos.Confirmadas.Should().HaveCount(confirmado ? 1 : 0);
        _senalizador.Senalados.Should().HaveCount(confirmado ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_cuenta_sin_rol_efectivo_Administrador_no_declara(bool capacidadConcedida)
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen, "GestorCae"), new(),
            capacidadConcedida ? new ParticipanteTecConcedido() : null);

        var resultado = await handler.Handle(Solicitud(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(capacidadConcedida
            ? "PerfilTrabajador.SoloAdministrador" : AutorizacionInboundErrores.SinCapacidad.Codigo);
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_Administrador_no_declara_para_un_Trabajador_de_otro_Tenant_aunque_su_cartera_no_recorte()
    {
        _repositorio.TrabajadorDelTenant = Guid.NewGuid();
        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        _repositorio.Perfil.Should().BeNull();
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Rechaza_un_riesgo_que_no_es_activo_en_el_catalogo_antes_de_guardar()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var solicitud = Solicitud() with { CodigosRiesgos = ["riesgo-retirado"] };

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(solicitud, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.RiesgoNoActivo);
        _repositorio.Perfil.Should().BeNull();
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Rechaza_la_edicion_con_version_obsoleta_sin_tocar_el_perfil()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        var solicitud = Solicitud();
        (await handler.Handle(solicitud, CancellationToken.None)).EsExitoso.Should().BeTrue();
        var perfil = _repositorio.Perfil!;

        var resultado = await handler.Handle(
            solicitud with { CodigoPuesto = "soldador", Version = Guid.NewGuid() }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        perfil.CodigoPuesto.Should().Be("montador");
        _guardado.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Rechaza_el_alta_con_la_version_de_un_perfil_que_ya_no_existe()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new())
            .Handle(Solicitud() with { Version = Guid.NewGuid() }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _repositorio.Altas.Should().Be(0);
        _guardado.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Traduce_el_23505_del_alta_a_conflicto()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _guardado.ExcepcionAlGuardar = new DbUpdateException("Duplicado", new ExcepcionPostgresFalsa("23505"));

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new())
            .Handle(Solicitud(), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _guardado.TokensDeGuardado.Should().ContainSingle();
    }

    [Fact]
    public async Task Traduce_el_23505_del_alta_de_la_version_de_manana_a_conflicto()
    {
        // Dos cambios a la vez sobre la versión de hoy dan de alta la misma versión de mañana: la clave única para a uno.
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _guardado.ExcepcionAlGuardar = new DbUpdateException("Duplicado", new ExcepcionPostgresFalsa("23505"));

        var resultado = await handler.Handle(
            Solicitud() with { CodigoPuesto = "soldador", Version = _repositorio.Perfil!.Version }, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _guardado.TokensDeGuardado.Should().HaveCount(2, "control: el alta de mañana llegó a intentar guardarse");
    }

    [Fact]
    public async Task Un_23514_que_no_es_de_un_disparador_del_perfil_se_propaga_en_el_alta_y_en_la_sustitucion()
    {
        // Solo la persistencia reconoce los disparadores por su nombre (PerfilTrabajadorRechazadoPorLaBaseException); otro 23514,
        // como el CHECK del convenio, es un error real y no se disfraza de conflicto.
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        _guardado.ExcepcionAlGuardar = new DbUpdateException("CHECK", new ExcepcionPostgresFalsa("23514"));
        await FluentActions.Awaiting(() => handler.Handle(Solicitud(), CancellationToken.None)).Should().ThrowAsync<DbUpdateException>();

        await AltaYVersionDeMananaAsync(handler);
        _guardado.ExcepcionAlGuardar = new DbUpdateException("CHECK", new ExcepcionPostgresFalsa("23514"));

        await FluentActions.Awaiting(() => handler.Handle(
                Solicitud() with { CodigoPuesto = "electricista", Version = _repositorio.Perfil!.Version }, CancellationToken.None))
            .Should().ThrowAsync<DbUpdateException>();
        _senalizador.Senalados.Should().HaveCount(2, "solo las dos declaraciones guardadas");
    }

    [Fact]
    public async Task La_version_de_manana_que_ya_empezo_para_la_base_es_conflicto_al_sustituirla()
    {
        // Revisión Codex de la #383, media 4: a medianoche, entre el cerrojo y el guardado, el disparador de D-1 protege la
        // versión que se sustituía.
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        await AltaYVersionDeMananaAsync(handler);
        _guardado.ExcepcionAlGuardar = Rechazo(MotivoRechazoPerfilTrabajador.VersionEmpezada);

        var resultado = await handler.Handle(
            Solicitud() with { CodigoPuesto = "electricista", Version = _repositorio.Perfil!.Version }, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _transaccion.Deshechas.Should().Be(1, "lo rechazado no se confirma");
        _senalizador.Senalados.Should().HaveCount(2, "sin guardar no hay señal");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_Trabajador_anonimizado_antes_del_guardado_responde_no_encontrado(bool sustitucion)
    {
        // Revisión Codex de la #383, media 4: la anonimización confirma tras la comprobación inicial y el disparador
        // TR_PerfilesTrabajador_TrabajadorNoAnonimizado para el INSERT (alta o versión de mañana) o el UPDATE (sustitución).
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        var solicitud = Solicitud();
        if (sustitucion)
        {
            await AltaYVersionDeMananaAsync(handler);
            solicitud = solicitud with { CodigoPuesto = "electricista", Version = _repositorio.Perfil!.Version };
        }
        _guardado.ExcepcionAlGuardar = Rechazo(MotivoRechazoPerfilTrabajador.TrabajadorAnonimizado);

        var resultado = await handler.Handle(solicitud, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        _transaccion.Deshechas.Should().Be(1);
        _senalizador.Senalados.Should().HaveCount(sustitucion ? 2 : 0, "sin guardar no hay señal");
    }

    [Fact]
    public async Task Lee_la_ultima_version_y_decide_despues_de_tomar_el_cerrojo_dentro_de_la_transaccion()
    {
        // Revisión Codex de la #383, media 3. Mata: leer la última versión antes del cerrojo (dos declaraciones aceptarían el
        // mismo token) o declarar fuera de la transacción (el cerrojo se soltaría antes del guardado).
        _repositorio.TrabajadorDelTenant = _trabajador;
        _repositorio.Llamadas = [];
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        _repositorio.AlBloquear = () => _transaccion.Ejecutadas.Should().Be(1, "el cerrojo se toma dentro de la transacción");
        _guardado.AlGuardar = () => _transaccion.Confirmadas.Should().Be(0, "el guardado va antes del COMMIT, con el cerrojo");

        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.Llamadas.Should().Equal("Bloquear", "Ultima", "Actividades", "Riesgos");
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Si_la_medianoche_cae_mientras_espera_el_cerrojo_decide_con_el_dia_de_despues()
    {
        // El día sale del cerrojo, no de antes de esperar: si la versión de mañana ya ha empezado, el cambio no la reescribe y
        // abre la del día siguiente. Mata: calcular el día antes de BloquearYObtenerHoyAsync.
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());
        await AltaYVersionDeMananaAsync(handler);
        var manana = _repositorio.Perfil!;
        _repositorio.AlBloquear = () => _reloj.Ahora = _reloj.Ahora.AddDays(1);

        var resultado = await handler.Handle(Solicitud() with { CodigoPuesto = "electricista", Version = manana.Version }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Perfil!.VigenteDesde.Should().Be(Hoy.AddDays(2));
        manana.CodigoPuesto.Should().Be("soldador", "D-1: ese día ya ha empezado");
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(1, false, true)]
    [InlineData(1, true, false)]
    [InlineData(1, true, true)]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    public async Task Si_otra_declaracion_confirma_entre_dos_intentos_el_reintento_es_conflicto_y_no_la_pisa(
        int previas, bool primerIntentoConfirmado, bool conVersion)
    {
        // Revisión Codex de la #383: con Version vacía, el reintento aplicaba otra vez la solicitud encima de la otra declaración.
        // Sin versiones previas (0) el primer intento observó «ninguna», que no es lo mismo que no haber observado nada.
        var datos = await BaseConVersionesPreviasAsync(previas);
        var handler = HandlerCon(datos);
        var solicitud = Solicitud() with { CodigoPuesto = "gruista", Version = conVersion ? datos.Ultima!.Version : Guid.Empty };
        PerfilTrabajador? otra = null;
        datos.Fallo = primerIntentoConfirmado ? FalloDelCommit.RespuestaPerdida : FalloDelCommit.SinConfirmar;
        datos.EntreIntentos = async () =>
        {
            (await handler.Handle(Solicitud() with { CodigoPuesto = "electricista" }, CancellationToken.None)).EsExitoso.Should().BeTrue();
            otra = datos.Ultima;
        };
        var senalesPrevias = _senalizador.Senalados.Count;

        var resultado = await handler.Handle(solicitud, CancellationToken.None);

        otra.Should().NotBeNull("control: la otra declaración confirmó entre los dos intentos");
        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        datos.Ultima!.Id.Should().Be(otra!.Id);
        datos.Ultima.Version.Should().Be(otra.Version, "la otra declaración conserva su token");
        datos.Ultima.CodigoPuesto.Should().Be("electricista", "y su contenido");
        datos.Confirmadas.Should().HaveCount(Math.Max(previas, primerIntentoConfirmado ? 2 : Math.Min(previas + 1, 2)));
        _senalizador.Senalados.Should().HaveCount(senalesPrevias + 1, "solo señala la otra declaración");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Si_el_primer_intento_no_confirmo_y_nada_ha_cambiado_el_reintento_aplica_la_solicitud(int previas, bool conVersion)
    {
        // Mata: reconocer siempre la escritura como propia (respondería éxito sin nada guardado), responder siempre conflicto y
        // guardar como observada la entidad, que el primer intento muta al sustituirla, en vez de una copia de sus valores.
        var datos = await BaseConVersionesPreviasAsync(previas);
        var solicitud = Solicitud() with { CodigoPuesto = "gruista", Version = conVersion ? datos.Ultima!.Version : Guid.Empty };
        datos.Fallo = FalloDelCommit.SinConfirmar;
        var entreIntentos = 0;
        datos.EntreIntentos = () =>
        {
            entreIntentos++;
            datos.Confirmadas.Should().HaveCount(previas, "control: el primer intento no confirmó")
                .And.NotContain(p => p.CodigoPuesto == "gruista");
            return Task.CompletedTask;
        };

        var resultado = await HandlerCon(datos).Handle(solicitud, CancellationToken.None);

        entreIntentos.Should().Be(1);
        resultado.EsExitoso.Should().BeTrue();
        datos.Ultima!.Id.Should().Be(resultado.Valor);
        datos.Ultima.CodigoPuesto.Should().Be("gruista");
        datos.Ultima.VigenteDesde.Should().Be(previas == 0 ? Hoy : Hoy.AddDays(1));
        datos.Confirmadas.Should().HaveCount(Math.Min(previas + 1, 2));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public async Task Si_el_primer_intento_confirmo_y_su_version_sigue_guardada_el_reintento_responde_exito(int previas, bool otraDespues)
    {
        // Con otraDespues, la otra declaración abre la versión de mañana y no toca la de hoy que confirmó el primer intento: la
        // última ha cambiado, pero la escritura se reconoce como propia y no hay nada que volver a aplicar.
        var datos = await BaseConVersionesPreviasAsync(previas);
        var handler = HandlerCon(datos);
        PerfilTrabajador? propia = null;
        datos.Fallo = FalloDelCommit.RespuestaPerdida;
        datos.EntreIntentos = async () =>
        {
            propia = datos.Ultima;
            if (otraDespues)
                (await handler.Handle(Solicitud() with { CodigoPuesto = "electricista" }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        };

        var resultado = await handler.Handle(Solicitud() with { CodigoPuesto = "gruista" }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(propia!.Id);
        datos.Confirmadas.Should().ContainSingle(p => p.CodigoPuesto == "gruista").Which.Version.Should().Be(propia.Version);
        datos.Ultima!.CodigoPuesto.Should().Be(otraDespues ? "electricista" : "gruista");
        datos.Confirmadas.Should().HaveCount(otraDespues ? 2 : Math.Min(previas + 1, 2));
    }

    /// <summary>Sin versiones (0), con la de hoy (1) o con la de hoy y la de mañana (2).</summary>
    private async Task<BaseConReintentos> BaseConVersionesPreviasAsync(int previas)
    {
        var datos = new BaseConReintentos(_trabajador, _reloj);
        foreach (var puesto in new[] { "montador", "soldador" }.Take(previas))
            (await HandlerCon(datos).Handle(Solicitud() with { CodigoPuesto = puesto }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        datos.Confirmadas.Should().HaveCount(previas);
        return datos;
    }

    private async Task AltaYVersionDeMananaAsync(DeclararPerfilTrabajadorCommandHandler handler)
    {
        _guardado.ExcepcionAlGuardar = null;
        _repositorio.Vaciar();
        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await handler.Handle(Solicitud() with { CodigoPuesto = "soldador", Version = _repositorio.Perfil!.Version }, CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        _repositorio.Perfil!.VigenteDesde.Should().Be(Hoy.AddDays(1), "control: la última es la de mañana");
    }

    private static PerfilTrabajadorRechazadoPorLaBaseException Rechazo(MotivoRechazoPerfilTrabajador motivo) =>
        new(motivo, new DbUpdateException("Disparador", new ExcepcionPostgresFalsa("23514")));

    [Theory]
    [InlineData(true, nameof(DeclararPerfilTrabajadorCommand.CodigosActividades))]
    [InlineData(false, nameof(DeclararPerfilTrabajadorCommand.CodigosRiesgos))]
    public void El_validador_admite_100_codigos_y_rechaza_101_en_cada_lista(bool actividades, string propiedad)
    {
        var validador = new DeclararPerfilTrabajadorCommandValidator();
        var codigos = Enumerable.Range(1, 101).Select(n => $"codigo-{n}").ToArray();
        var solicitud = Solicitud();
        var limite = actividades
            ? solicitud with { CodigosActividades = codigos[..100] }
            : solicitud with { CodigosRiesgos = codigos[..100] };
        var exceso = actividades
            ? solicitud with { CodigosActividades = codigos }
            : solicitud with { CodigosRiesgos = codigos };

        validador.Validate(limite).IsValid.Should().BeTrue();
        validador.Validate(exceso).Errors.Should().ContainSingle().Which.PropertyName.Should().Be(propiedad);
    }

    [Fact]
    public async Task Entrega_al_guardado_la_entidad_auditable_con_los_codigos_enmascarados()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _guardado.AlGuardar = () =>
        {
            _repositorio.Perfil.Should().NotBeNull();
            var auditable = _repositorio.Perfil.Should().BeAssignableTo<IPropiedadesSensiblesAuditoria>().Subject;
            auditable.PropiedadesSensiblesAuditoria.Should().BeEquivalentTo(
                ["CodigoPuesto", "CodigoConvenio", "CodigosActividades", "CodigosRiesgos"]);
        };

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _guardado.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Emite_la_senal_del_perfil_despues_de_guardar_el_alta_y_cada_actualizacion()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _guardado.AlGuardar = () => _senalizador.Senalados.Should().BeEmpty("la señal sale después de guardar, nunca antes");
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());

        (await handler.Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _senalizador.Senalados.Should().Equal([_trabajador], "IN-43b: el alta avisa con el id del Trabajador");

        _guardado.AlGuardar = () => _senalizador.Senalados.Should().HaveCount(1, "la de la actualización, después de guardarla");
        var cambio = Solicitud() with { CodigoPuesto = "soldador", Version = _repositorio.Perfil!.Version };
        (await handler.Handle(cambio, CancellationToken.None)).EsExitoso.Should().BeTrue();

        _senalizador.Senalados.Should().Equal([_trabajador, _trabajador]);
        _senalizador.DocumentosSenalados.Should().BeEmpty("declarar el perfil no señala Documentos");
        _senalizador.Tokens.Should().OnlyContain(t => t == CancellationToken.None,
            "con el perfil guardado, cancelar la petición no debe perder la señal");
    }

    [Fact]
    public async Task Sin_guardar_no_hay_senal()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        var handler = Handler(Usuario(PapelActivo.TenantDeOrigen), new());

        // Rechazos antes de guardar: riesgo fuera del catálogo, alta con versión, Trabajador de otro Tenant y sin capacidad.
        (await handler.Handle(Solicitud() with { CodigosRiesgos = ["riesgo-retirado"] }, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await handler.Handle(Solicitud() with { Version = Guid.NewGuid() }, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await handler.Handle(Solicitud() with { TrabajadorId = Guid.NewGuid() }, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await Handler(Usuario(PapelActivo.TenantDeOrigen, "GestorCae"), new()).Handle(Solicitud(), CancellationToken.None))
            .EsFallido.Should().BeTrue();

        // Y un alta cuyo guardado choca con otra (23505), que se responde como conflicto.
        _guardado.ExcepcionAlGuardar = new DbUpdateException("Duplicado", new ExcepcionPostgresFalsa("23505"));
        (await handler.Handle(Solicitud(), CancellationToken.None)).Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        _guardado.TokensDeGuardado.Should().ContainSingle("control: el alta llegó a intentar guardarse");

        _senalizador.Senalados.Should().BeEmpty("solo se avisa de un perfil guardado");
    }

    [Fact]
    public async Task Un_fallo_inesperado_al_guardar_se_propaga_sin_senal()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _guardado.ExcepcionAlGuardar = new DbUpdateException("Otro fallo");

        await FluentActions.Awaiting(() => Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None))
            .Should().ThrowAsync<DbUpdateException>();

        _senalizador.Senalados.Should().BeEmpty("el perfil no se guardó");
    }

    [Fact]
    public async Task Si_la_senal_falla_el_perfil_queda_guardado_y_se_responde_exito()
    {
        _repositorio.TrabajadorDelTenant = _trabajador;
        _senalizador.Falla = true;

        var resultado = await Handler(Usuario(PapelActivo.TenantDeOrigen), new()).Handle(Solicitud(), CancellationToken.None);

        // Mata: dejar que la excepción de la señal salga del handler (el perfil guardado parecería no guardado).
        _senalizador.Senalados.Should().ContainSingle("control: la señal se intentó");
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(_repositorio.Perfil!.Id);
        _guardado.VecesGuardado.Should().Be(1);
    }

    private readonly SenalizadorFalso _senalizador = new();

    /// <summary>Anota las señales de perfil pedidas; con <see cref="Falla"/>, lanza como lo haría la función sin contexto firmado.</summary>
    private sealed class SenalizadorFalso : CaeManager.Application.Inbound.Senales.ISenalizadorInbound
    {
        public bool Falla { get; set; }

        public List<Guid> Senalados { get; } = [];

        public List<CancellationToken> Tokens { get; } = [];

        // Anota en vez de lanzar: el handler se traga las excepciones de la señal, así que lanzar no se vería.
        public List<Guid> DocumentosSenalados { get; } = [];

        public Task RecuperarSenalAsync(Guid eventoId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Solo el despachador recupera señales.");

        public Task SenalarDocumentoSubidoAsync(Guid documentoId, CancellationToken cancellationToken = default)
        {
            DocumentosSenalados.Add(documentoId);
            return Task.CompletedTask;
        }

        public Task SenalarPerfilTrabajadorCambiadoAsync(Guid trabajadorId, CancellationToken cancellationToken = default)
        {
            Senalados.Add(trabajadorId);
            Tokens.Add(cancellationToken);
            return Falla ? throw new InvalidOperationException("Sin contexto firmado.") : Task.CompletedTask;
        }
    }

    private DeclararPerfilTrabajadorCommand Solicitud() => new(_trabajador, "montador", ["soldadura"], ["polvo"], "01234567890123");

    private UsuarioFalso Usuario(PapelActivo papel, string rol = "Administrador") =>
        new(papel == PapelActivo.Outbound ? Guid.NewGuid() : _tenantTec, papel, rol);

    private DeclararPerfilTrabajadorCommandHandler Handler(
        UsuarioFalso usuario, AlcanceDatosServiceFalso cartera, IAutorizacionInbound? autorizacion = null) =>
        new(autorizacion ?? new AutorizacionInbound(usuario), usuario, cartera, _repositorio, _guardado, _transaccion, _senalizador,
            new Configuracion.TenantActualFijo(_tenantTec), new InvalidadorAlcanceInerte(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeclararPerfilTrabajadorCommandHandler>.Instance);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cerrar_sesion_entre_intentos_conserva_la_senal_de_lo_confirmado_sin_devolver_el_perfil(bool confirmado)
    {
        var usuario = Usuario(PapelActivo.TenantDeOrigen);
        var datos = new BaseConReintentos(_trabajador, _reloj)
        {
            Fallo = confirmado ? FalloDelCommit.RespuestaPerdida : FalloDelCommit.SinConfirmar,
            EntreIntentos = () =>
            {
                usuario.SesionCerrada = true;
                return Task.CompletedTask;
            }
        };
        var resultado = await HandlerCon(datos, usuarioPrueba: usuario).Handle(Solicitud(), CancellationToken.None);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        datos.Confirmadas.Should().HaveCount(confirmado ? 1 : 0);
        _senalizador.Senalados.Should().HaveCount(confirmado ? 1 : 0);
    }

    private DeclararPerfilTrabajadorCommandHandler HandlerCon(BaseConReintentos datos,
        IAutorizacionInbound? puerta = null, UsuarioFalso? usuarioPrueba = null)
    {
        var usuario = usuarioPrueba ?? Usuario(PapelActivo.TenantDeOrigen);
        return new(puerta ?? new AutorizacionInbound(usuario), usuario, new AlcanceDatosServiceFalso(), datos, datos, datos, _senalizador,
            new Configuracion.TenantActualFijo(_tenantTec), new InvalidadorAlcanceInerte(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeclararPerfilTrabajadorCommandHandler>.Instance);
    }

    // Mediodía en Madrid del día de negocio Hoy, lejos de la medianoche.
    private static readonly DateOnly Hoy = new(2026, 12, 8);
    private readonly RelojMovil _reloj = new();

    private sealed class RelojMovil : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = new(2026, 12, 8, 11, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed class UsuarioFalso(Guid origen, PapelActivo papel, string rol)
        : CurrentUserServiceFalso(Guid.NewGuid(), rol, origen), ICurrentUserService
    {
        public bool SesionCerrada { get; set; }
        Task<Guid?> ICurrentUserService.ObtenerUsuarioActualIdAsync() =>
            SesionCerrada ? Task.FromResult<Guid?>(null) : base.ObtenerUsuarioActualIdAsync();

        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class ParticipanteTecConcedido : IAutorizacionInbound
    {
        public bool Revocada { get; set; }
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(!Revocada && capacidad == CapacidadInbound.ParticipanteTec);
    }

    private sealed class AlcanceCarteraRegistrado : AlcanceDatosServiceFalso, IAlcanceDatosService
    {
        public int ConsultasDeTrabajadores { get; private set; }
        public bool Retirada { get; set; }

        Task<IReadOnlyList<Guid>?> IAlcanceDatosService.ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken)
        {
            ConsultasDeTrabajadores++;
            if (Retirada)
                return Task.FromResult<IReadOnlyList<Guid>?>([]);
            return base.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        }
    }

    private sealed class ExcepcionPostgresFalsa(string estadoSql) : DbException
    {
        public override string? SqlState { get; } = estadoSql;
    }

    private enum FalloDelCommit
    {
        Ninguno,
        SinConfirmar,
        RespuestaPerdida,
    }

    /// <summary>
    /// Persistencia en memoria que repite la operación una vez cuando el COMMIT falla, como <c>TransaccionDeComando</c> con la
    /// estrategia de reintentos: cada intento empieza sin entidades seguidas, cada lectura materializa lo confirmado, la entidad
    /// leída se muta en el sitio y guardar una modificada renueva su token (<c>ConcurrenciaOptimistaInterceptor</c>).
    /// </summary>
    private sealed class BaseConReintentos(Guid trabajador, TimeProvider reloj)
        : IPerfilTrabajadorRepository, IUnitOfWork, ITransaccionDeComando
    {
        private readonly List<PerfilTrabajador> _seguidas = [];
        private List<PerfilTrabajador>? _guardadas;

        public List<PerfilTrabajador> Confirmadas { get; private set; } = [];

        public PerfilTrabajador? Ultima => Confirmadas.MaxBy(p => p.VigenteDesde);

        /// <summary>Cómo falla el próximo COMMIT; se consume al fallar.</summary>
        public FalloDelCommit Fallo { get; set; }

        /// <summary>Corre entre el intento fallido y el reintento, con el cerrojo ya suelto.</summary>
        public Func<Task>? EntreIntentos { get; set; }

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                _seguidas.Clear();
                _guardadas = null;
                var resultado = await operacion(cancellationToken);
                if (resultado.EsFallido)
                    return resultado;

                var fallo = Fallo;
                Fallo = FalloDelCommit.Ninguno;
                if (fallo != FalloDelCommit.SinConfirmar)
                    Confirmadas = _guardadas ?? Confirmadas;
                if (fallo == FalloDelCommit.Ninguno)
                    return resultado;
                if (EntreIntentos is { } entreIntentos)
                    await entreIntentos();
            }
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            foreach (var entidad in _seguidas.Where(s => Confirmadas.Any(c => c.Id == s.Id && !MismoContenido(c, s))))
                Fijar(entidad, nameof(PerfilTrabajador.Version), Guid.NewGuid());
            _guardadas = [.. Confirmadas.Where(c => _seguidas.All(s => s.Id != c.Id)), .. _seguidas.Select(Copia)];
            return Task.FromResult(_seguidas.Count);
        }

        public Task<IReadOnlyList<DeclaracionPerfilTrabajador>> ObtenerDosUltimasAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken)
        {
            if (Ultima is not { } ultima)
                return Task.FromResult<PerfilTrabajador?>(null);
            var entidad = Copia(ultima);
            _seguidas.Add(entidad);
            return Task.FromResult<PerfilTrabajador?>(entidad);
        }

        public void Agregar(PerfilTrabajador perfil) => _seguidas.Add(perfil);

        public Task<bool> CoincideVersionGuardadaAsync(PerfilTrabajador esperada, CancellationToken cancellationToken) =>
            Task.FromResult(Confirmadas.Any(c => c.Id == esperada.Id && c.Version == esperada.Version && MismoContenido(c, esperada)));

        public Task<DateOnly?> BloquearYObtenerHoyAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult<DateOnly?>(trabajadorId == trabajador ? DiaDeNegocio.Hoy(reloj) : null);

        public Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult(trabajadorId == trabajador);

        public Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        private static bool MismoContenido(PerfilTrabajador una, PerfilTrabajador otra) =>
            una.VigenteDesde == otra.VigenteDesde && una.CodigoPuesto == otra.CodigoPuesto && una.CodigoConvenio == otra.CodigoConvenio
            && una.CodigosActividades.SequenceEqual(otra.CodigosActividades) && una.CodigosRiesgos.SequenceEqual(otra.CodigosRiesgos);

        private static PerfilTrabajador Copia(PerfilTrabajador origen)
        {
            var copia = PerfilTrabajador.Declarar(origen.TrabajadorId, origen.CodigoPuesto, origen.CodigosActividades,
                origen.CodigosRiesgos, origen.CodigoConvenio, origen.VigenteDesde);
            Fijar(copia, nameof(PerfilTrabajador.Id), origen.Id);
            Fijar(copia, nameof(PerfilTrabajador.Version), origen.Version);
            return copia;
        }

        private static void Fijar(PerfilTrabajador perfil, string propiedad, Guid valor) =>
            typeof(PerfilTrabajador).GetProperty(propiedad)!.SetValue(perfil, valor);
    }

    private sealed class Repositorio(TimeProvider reloj) : IPerfilTrabajadorRepository
    {
        public Guid TrabajadorDelTenant { get; set; }
        public PerfilTrabajador? Perfil { get; private set; }
        public int Altas { get; private set; }

        /// <summary>Corre al tomar el cerrojo, antes de calcular el día: para simular la espera o comprobar dónde se toma.</summary>
        public Action? AlBloquear { get; set; }

        /// <summary>Si no es nula, anota el orden de las llamadas de la declaración.</summary>
        public List<string>? Llamadas { get; set; }

        public Task<bool> ExisteTrabajadorDelTenantAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult(trabajadorId == TrabajadorDelTenant);

        public Task<bool> ActividadesActivasAsync(IReadOnlyList<string> codigosActividades, CancellationToken cancellationToken)
        {
            Llamadas?.Add("Actividades");
            return Task.FromResult(codigosActividades.All(c => c == "soldadura"));
        }

        public Task<bool> RiesgosActivosAsync(IReadOnlyList<string> codigosRiesgos, CancellationToken cancellationToken)
        {
            Llamadas?.Add("Riesgos");
            return Task.FromResult(codigosRiesgos.All(c => c == "polvo"));
        }

        // Como la base: el día de Madrid del reloj en el momento del cerrojo.
        public Task<DateOnly?> BloquearYObtenerHoyAsync(Guid trabajadorId, CancellationToken cancellationToken)
        {
            Llamadas?.Add("Bloquear");
            AlBloquear?.Invoke();
            return Task.FromResult<DateOnly?>(trabajadorId == TrabajadorDelTenant ? DiaDeNegocio.Hoy(reloj) : null);
        }

        public Task<bool> CoincideVersionGuardadaAsync(PerfilTrabajador esperada, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Esta transacción falsa no reintenta.");

        // Como la base: la de inicio más reciente. Perfil es la última dada de alta, que siempre es esa.
        public Task<PerfilTrabajador?> ObtenerUltimaAsync(Guid trabajadorId, CancellationToken cancellationToken)
        {
            Llamadas?.Add("Ultima");
            return Task.FromResult(Perfil);
        }

        private PerfilTrabajador? _anterior;

        public Task<IReadOnlyList<DeclaracionPerfilTrabajador>> ObtenerDosUltimasAsync(Guid trabajadorId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DeclaracionPerfilTrabajador>>(new[] { Perfil, _anterior }
                .OfType<PerfilTrabajador>().Where(p => p.TrabajadorId == trabajadorId)
                .Select(p => new DeclaracionPerfilTrabajador(p.VigenteDesde, p.CodigoPuesto,
                    p.CodigosActividades, p.CodigosRiesgos, p.Version)).ToList());

        public void Vaciar() => Perfil = _anterior = null;

        public void Agregar(PerfilTrabajador perfil)
        {
            _anterior = Perfil;
            Perfil = perfil;
            Altas++;
        }
    }
}
