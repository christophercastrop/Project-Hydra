using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Los Commands del consentimiento único y de la revocación por Tenant TCE (B-09b, PR 1) bajo <c>cae_app_runtime</c> con
/// contexto firmado por Tenant: lo que escriben sus handlers, con el repositorio y el lector reales, corta o devuelve la
/// lectura del Tenant TCE en SQL, y un Tenant TEC no escribe el consentimiento de otro. TCE es el Tenant del Cliente
/// empresarial, con un contrato de acceso vinculado con TEC; TEC, el Tenant de la Empresa contratista y Tenant propietario
/// de sus Documentos; OTRO_TEC, otro Tenant contratista sin ningún contrato con TCE. La confirmación del par (C3) se siembra
/// con el dominio, porque su Command es la PR 2; la capacidad la prueba Application, aquí la puerta deja pasar.
/// </summary>
public partial class ConsentimientoLecturaCommandsBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroTec = new("Tenant de otra Empresa contratista");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _segundaAdministradoraTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();

    /// <summary>Cuenta de TEC que en la base es Gestor CAE, no Administrador (B9-2).</summary>
    private readonly Guid _gestorTec = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private const string Pagador = "cus_PagadorConsentimientoCommands";

    private Guid _contrato;
    private Guid _deEmpresa;
    private Guid _empresaTec;
    private Guid _empresaOtroTec;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tec, _otroTec);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _segundaAdministradoraTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioOtroTec, _otroTec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _gestorTec, _tec.Id, roles[Roles.GestorCae]);

            var propia = new Empresa("Cliente empresarial propia", "B10380186");
            var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(propia, contratistaLocal);
            var centro = new Centro(propia.Id, propia.Id, "Centro de trabajo");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            var contrato = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            _contrato = contrato.Id;
            await PedidosDelCentroDePrueba.PedirAsync(contexto, centro.Id, PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.Seguro);
        }

        await using (var contexto = Contexto(_tec.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.Add(propia);
            var deEmpresa = new TipoDocumento("Seguro de responsabilidad civil", null, false, 1, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            contexto.TiposDocumento.Add(deEmpresa);
            await contexto.SaveChangesAsync();
            var documento = Documento.DeEmpresa(propia.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/empresa.pdf");
            contexto.Documentos.Add(documento);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            _deEmpresa = documento.Id;
            _empresaTec = propia.Id;
        }

        // TEC, bajo el runtime: confirma a TCE (dominio; el Command es la PR 2) y consiente por el Command.
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            contexto.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_tce.Id, _usuarioTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Dar(c, u, t).Handle(Solicitud(), default)))
            .EsExitoso.Should().BeTrue();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task La_Participacion_eliminada_oculta_el_contrato_pero_permite_revocar_antes_de_volver_a_participar()
    {
        async Task MarcarEliminadaAsync(bool eliminada)
        {
            // Solo la identidad propietaria prepara la baja lógica. El estado sigue en Activa y el contrato no cambia.
            await using var contexto = Contexto(_tce.Id);
            (await contexto.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public."ParticipacionesContratoAcceso" SET "EstaEliminado" = {eliminada}
                 WHERE "ContratoAccesoId" = {_contrato} AND "Estado" = 'Activa'
                """)).Should().Be(1);
        }

        static Task<bool> MenuAsync(CaeManagerDbContext contexto) =>
            new TieneContratoAccesoVinculadoQueryHandler(new LectorContratosVinculadosTecEnBase(contexto), new PuertaQuePermite(), contexto)
                .Handle(new TieneContratoAccesoVinculadoQuery(), default);

        await LeeAsync("control antes de la baja lógica");
        await MarcarEliminadaAsync(true);
        await using (var otro = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            (await MenuAsync(otro)).Should().BeFalse("otro Tenant sin contratos ni autorización no ve el grupo");
            var vacio = await Quien(otro, Usuario(_otroTec.Id, _usuarioOtroTec), _otroTec.Id).Handle(new ObtenerQuienLeeQuery(), default);
            vacio!.Consentimiento.Should().BeNull();
            vacio.TenantsTce.Should().BeEmpty();
        }

        await using (var tec = Contexto(_tec.Id, _usuarioTec))
        {
            (await new LectorContratosVinculadosTecEnBase(tec).ContratosVinculadosAsync()).Should().BeEmpty();
            (await MenuAsync(tec)).Should().BeTrue();
            var quien = await Quien(tec, Usuario(_tec.Id, _usuarioTec), _tec.Id).Handle(new ObtenerQuienLeeQuery(), default);
            quien!.Consentimiento.Should().NotBeNull();
            var tce = quien.TenantsTce.Should().ContainSingle().Subject;
            tce.TenantTceId.Should().Be(_tce.Id);
            tce.Contratos.Should().BeEmpty();
            tce.Nombre.Should().BeNull();
            tce.Estado.Should().Be(EstadoLecturaTenantTce.SinContratoEnVigor);
            (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(tce.TenantTceId), default)))
                .EsExitoso.Should().BeTrue();
        }

        await MarcarEliminadaAsync(false);
        await using var recarga = Contexto(_tec.Id, _usuarioTec);
        (await new LectorContratosVinculadosTecEnBase(recarga).ContratosVinculadosAsync()).Should().ContainSingle();
        await NoLeeAsync("la revocación del par sigue vigente al reaparecer el contrato");
    }

    [Fact]
    public async Task Revocado_por_el_Command_el_Tenant_TCE_no_lee_y_restablecido_por_el_Command_vuelve_a_leer()
    {
        await LeeAsync("control: consentimiento por el Command, contrato vinculado y par confirmado");

        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(_tce.Id), default)))
            .EsExitoso.Should().BeTrue();
        await NoLeeAsync("revocación vigente para el Tenant TCE");

        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(_tce.Id), default)))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.LecturaYaRevocada.Codigo);

        var restablecer = await RestablecimientoVistoAsync(_usuarioTec);
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Restablecer(c, u, t).Handle(restablecer, default)))
            .EsExitoso.Should().BeTrue();
        await LeeAsync("revocación restablecida");
    }

    /// <summary>Regla confirmada por Chris, 2026-12-02, ahora a través de los Commands.</summary>
    [Fact]
    public async Task La_revocacion_por_Command_sobrevive_a_la_revocacion_global_y_al_consentimiento_nuevo_por_Command()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(_tce.Id), default)))
            .EsExitoso.Should().BeTrue();
        var restablecer = await RestablecimientoVistoAsync(_usuarioTec);
        var revocar = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(revocar, default)))
            .EsExitoso.Should().BeTrue();
        await NoLeeAsync("consentimiento revocado");

        // Mutante: sin EsPropia, la contraparte convierte la única Empresa propia en dos candidatas.
        await using (var siembra = Contexto(_tec.Id))
        {
            siembra.Empresas.Add(Empresa.CrearComoContraparte("Empresa contraparte", "B10380236"));
            await siembra.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var panorama = await Quien(contexto, Usuario(_tec.Id, _usuarioTec), _tec.Id).Handle(new ObtenerQuienLeeQuery(), default);
            panorama!.Autorizante.Should().Be(new EmpresaAutorizanteTec("Empresa contratista", "B10380194", _empresaTec));
        }

        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Dar(c, u, t).Handle(Solicitud(), default)))
            .EsExitoso.Should().BeTrue();
        await NoLeeAsync("la revocación del Tenant TCE sigue vigente con el consentimiento nuevo");

        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Restablecer(c, u, t).Handle(restablecer, default)))
            .EsExitoso.Should().BeTrue();
        await LeeAsync("con el consentimiento nuevo y la revocación restablecida");
    }

    [Fact]
    public async Task Al_cambiar_de_Empresa_se_revoca_la_anterior_y_solo_se_lee_la_elegida_por_el_Tenant_propietario()
    {
        await SembrarPropiaDelOtroTecAsync();
        var segunda = new Empresa("Segunda", "B10380236");
        await using (var siembra = Contexto(_tec.Id))
        {
            siembra.Empresas.Add(segunda);
            await siembra.SaveChangesAsync();
        }
        await LeeAsync("la primera elección sigue vigente aunque aparezca otra Empresa propia");

        var revocar = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(revocar, default))).EsExitoso.Should().BeTrue();
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        var consulta = Quien(contexto, Usuario(_tec.Id, _usuarioTec), _tec.Id);
        var panorama = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        panorama!.Autorizante.Should().BeNull();
        panorama.OpcionesAutorizantes.Should().HaveCount(2);
        var elegida = panorama.OpcionesAutorizantes.Single(e => e.EmpresaId == segunda.Id);
        var falsa = elegida with { EmpresaId = _empresaOtroTec };
        var solicitud = Solicitud() with { AutorizanteMostrada = falsa };
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Dar(c, u, t).Handle(solicitud, default)))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.TextoCambiado.Codigo);

        var correcta = solicitud with { AutorizanteMostrada = elegida };
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => Dar(c, u, t).Handle(correcta, default))).EsExitoso.Should().BeTrue();
        var trasCambio = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        trasCambio!.EmpresaAutorizada!.EmpresaId.Should().Be(segunda.Id);
        await using var contextoTce = Contexto(_tce.Id, _usuarioTce);
        var lector = new LectorDocumentosInboundEnBase(contextoTce);
        (await lector.AutorizacionDelContratoAsync(_contrato))!.IncluyeDocumentosEmpresa.Should().BeTrue();
        (await lector.DocumentosAutorizadosAsync(_contrato)).Should().BeEmpty("la segunda Empresa aún no tiene documentos");
        (await lector.ArchivoAutorizadoAsync(_contrato, _deEmpresa)).Should().BeNull("revocar retira el acceso a la primera");
    }

    [Fact]
    public async Task El_consentimiento_recupera_su_confirmacion_sin_repetirse()
    {
        var revocar = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
        (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(revocar, default)))
            .EsExitoso.Should().BeTrue();
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            var retirar = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
            (await EjecutarAsync(_tec.Id, _usuarioTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(retirar, default)))
                .EsExitoso.Should().BeTrue();
        });
        await using var contexto = Contexto(_tec.Id, _usuarioTec, perdida: perdida);

        var resultado = await Dar(contexto, Usuario(_tec.Id, _usuarioTec), _tec.Id).Handle(Solicitud(), default);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        (await ConsentimientosAsync(_tec.Id)).Should().HaveCount(2).And.OnlyContain(c => c.Revocado);
        await NoLeeAsync("la revocación posterior se conserva");
    }

    [Fact]
    public async Task Con_solo_una_Empresa_contraparte_no_hay_autorizante_ni_se_puede_conceder()
    {
        // Mutante: usar la única Empresa del Tenant TEC cuando no hay ninguna propia.
        var contraparte = Empresa.CrearComoContraparte("Empresa contraparte", "B10380236");
        await using (var siembra = Contexto(_otroTec.Id))
        {
            siembra.Empresas.Add(contraparte);
            await siembra.SaveChangesAsync();
        }

        await using var contexto = Contexto(_otroTec.Id, _usuarioOtroTec);
        var usuario = Usuario(_otroTec.Id, _usuarioOtroTec);
        var panorama = await Quien(contexto, usuario, _otroTec.Id).Handle(new ObtenerQuienLeeQuery(), default);
        panorama!.Autorizante.Should().BeNull();
        panorama.DatosEmpresaIncompletos.Should().BeTrue();
        var solicitud = new DarConsentimientoLecturaCommand(TextoAutorizacionUnica.Vigente.Version,
            new EmpresaAutorizanteTec("Empresa contraparte", "B10380236", contraparte.Id));
        var resultado = await Dar(contexto, usuario, _otroTec.Id).Handle(solicitud, default);
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.TextoCambiado.Codigo);
        (await contexto.ConsentimientosLecturaDocumental.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Un_Tenant_TEC_no_escribe_ni_revoca_el_consentimiento_de_otro_ni_revoca_a_un_Tenant_TCE_sin_contrato()
    {
        await SembrarPropiaDelOtroTecAsync();
        var revocar = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, (c, u, t) => RevocarGlobal(c, u, t).Handle(revocar, default)))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinConsentimiento.Codigo, "el consentimiento de TEC no existe para OTRO_TEC");
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(_tce.Id), default)))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinContratoVinculado.Codigo, "OTRO_TEC no tiene ningún contrato con TCE");
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, (c, u, t) => Dar(c, u, t).Handle(SolicitudOtraEmpresa(), default)))
            .EsExitoso.Should().BeTrue("el consentimiento de OTRO_TEC es suyo: no choca con el de TEC");

        await using (var contexto = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            var insertar = () => contexto.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO public."ConsentimientosLecturaDocumental" ("Id", "TenantId", "OtorgadoPorUsuarioId", "OtorgadoEnUtc", "VersionTexto")
                VALUES ({Guid.NewGuid()}, {_tec.Id}, {_usuarioOtroTec}, now(), 'v9')
                """);
            (await insertar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege,
                "la política de RLS no deja escribir en el Tenant TEC desde otro Tenant");
        }

        (await ConsentimientosAsync(_tec.Id)).Should().ContainSingle().Which.Should().Be((TextoAutorizacionUnica.Vigente.Version, false),
            "el consentimiento de TEC sigue siendo el suyo, sin revocar");
        await LeeAsync("nada de lo que hizo OTRO_TEC toca la lectura que da TEC");
    }

    /// <summary>
    /// B9-2 (Chris, 2026-12-03), bajo el runtime y con el predicado real leído en Identity: una cuenta de TEC que en la base
    /// es Gestor CAE pero cuya sesión declara rol efectivo Administrador no da, no revoca y no restablece, y no deja filas.
    /// </summary>
    [Fact]
    public async Task Una_cuenta_de_TEC_que_no_es_Administrador_en_la_base_no_decide_la_lectura_aunque_la_sesion_lo_declare()
    {
        await NingunaEscrituraDeAsync(_gestorTec, tenantDeLaSesion: null);
    }

    /// <summary>
    /// B9-2: el Administrador de otra organización (cuenta Administrador de OTRO_TEC) que opera TEC, como haría el
    /// Administrador de un Operador CAE externo por Asignación de Operación o con encargo pleno, tampoco decide la lectura.
    /// </summary>
    [Fact]
    public async Task El_Administrador_con_cuenta_de_otro_Tenant_que_opera_TEC_no_decide_la_lectura()
    {
        await NingunaEscrituraDeAsync(_usuarioOtroTec, tenantDeLaSesion: _otroTec.Id);
    }

    private async Task NingunaEscrituraDeAsync(Guid usuario, Guid? tenantDeLaSesion)
    {
        var revocar = new RevocarConsentimientoLecturaCommand(await ConsentimientoVigenteAsync());
        var resultados = new[]
        {
            await EjecutarAsync(_tec.Id, usuario, (c, u, t) => Dar(c, u, t).Handle(Solicitud(), default), tenantDeLaSesion),
            await EjecutarAsync(_tec.Id, usuario, (c, u, t) => RevocarGlobal(c, u, t).Handle(revocar, default), tenantDeLaSesion),
            await EjecutarAsync(_tec.Id, usuario, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(_tce.Id), default), tenantDeLaSesion),
            await EjecutarAsync(_tec.Id, usuario, (c, u, t) => Restablecer(c, u, t).Handle(new RestablecerLecturaTenantTceCommand(_tce.Id, Guid.NewGuid()), default), tenantDeLaSesion),
        };

        foreach (var resultado in resultados)
            resultado.Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia.Codigo);

        (await ConsentimientosAsync(_tec.Id)).Should().ContainSingle().Which.Should().Be((TextoAutorizacionUnica.Vigente.Version, false),
            "ni se dio otro consentimiento ni se revocó el de TEC");
        (await RevocacionesAsync(_tec.Id)).Should().Be(0, "no se revocó a ningún Tenant TCE");
        await LeeAsync("la lectura que da TEC sigue igual");
    }

    [Fact]
    public async Task El_registro_bajo_RLS_solo_pagina_aperturas_propias_sin_identificar_a_la_persona_lectora_ni_generar_lecturas()
    {
        await SembrarPropiaDelOtroTecAsync();
        await using var otro = Contexto(_otroTec.Id, _usuarioOtroTec);
        otro.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Rechazar(_tce.Id, _usuarioOtroTec, DateTime.UtcNow));
        await otro.SaveChangesAsync();

        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var consulta = Quien(tec, Usuario(_tec.Id, _usuarioTec), _tec.Id);
        var filtro = new FiltroAperturas(_tce.Id);
        var solicitud = new ObtenerQuienLeeQuery { Registro = filtro };
        await using var tce = Contexto(_tce.Id, _usuarioTce);
        var lector = new LectorDocumentosInboundEnBase(tce);
        (await lector.DocumentosAutorizadosAsync(_contrato)).Should().ContainSingle();
        var listado = (await consulta.Handle(solicitud, default))!.Registro!;
        listado.Aperturas.Should().BeEmpty();
        listado.Documentos.Should().BeEmpty();

        for (var i = 0; i < 21; i++)
            (await lector.ArchivoAutorizadoAsync(_contrato, _deEmpresa)).Should().NotBeNull();

        var esperadas = await tec.AccesosLecturaInbound.Where(a => a.Tipo == TipoAccesoLecturaInbound.Apertura)
            .OrderByDescending(a => a.MomentoUtc).ThenByDescending(a => a.Id).Select(a => a.Id).ToListAsync();
        esperadas.Should().HaveCount(21);
        var primera = (await consulta.Handle(solicitud, default))!.Registro!;
        primera.Documentos.Should().ContainSingle(d => d.DocumentoId == _deEmpresa && d.Tipo == "Seguro de responsabilidad civil")
            .Which.TitularDocumento.Should().Be("Empresa contratista");
        primera.Siguiente.Should().NotBeNull();
        var siguiente = solicitud with { Registro = filtro with { DespuesDe = primera.Siguiente } };
        var segunda = (await consulta.Handle(siguiente, default))!.Registro!;
        segunda.Siguiente.Should().BeNull();
        primera.Aperturas.Concat(segunda.Aperturas).Select(a => a.AccesoId).Should().Equal(esperadas);
        System.Text.Json.JsonSerializer.Serialize(primera).Should().NotContain(_usuarioTce.ToString()).And.NotContain("Usuario");
        (await tec.AccesosLecturaInbound.CountAsync()).Should().Be(22, "consultar el historial no crea lecturas");

        var consultaOtra = Quien(otro, Usuario(_otroTec.Id, _usuarioOtroTec), _otroTec.Id);
        var ajena = (await consultaOtra.Handle(solicitud, default))!.Registro!;
        ajena.Aperturas.Should().BeEmpty();
        ajena.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task El_registro_bajo_RLS_conserva_la_apertura_y_el_tipo_pero_no_el_nombre_del_Trabajador_de_baja()
    {
        await using var siembra = Contexto(_tec.Id);
        var empresa = await siembra.Empresas.SingleAsync(e => e.EsPropia);
        var ana = Trabajador.DeEmpresa(empresa.Id, "Ana", "Pérez", "12345678Z");
        var tipo = new TipoDocumento("Formación PRL", null, false, 2, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        siembra.Trabajadores.Add(ana);
        siembra.TiposDocumento.Add(tipo);
        await siembra.SaveChangesAsync();
        var documento = Documento.DeTrabajador(ana.Id, tipo.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/ana.pdf");
        siembra.Documentos.Add(documento);
        await siembra.SaveChangesAsync();

        await using var tce = Contexto(_tce.Id, _usuarioTce);
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var centro = await tce.ContratosAcceso.Where(c => c.Id == _contrato).Select(c => c.CentroId).SingleAsync();
        tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _tce.Id, _contrato, centro, ana.Id, _usuarioTec, DateTime.UtcNow));
        await tec.SaveChangesAsync();
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id);
        var lector = new LectorDocumentosInboundEnBase(tce);
        (await lector.ArchivoAutorizadoAsync(_contrato, documento.Id)).Should().NotBeNull();

        var consulta = Quien(tec, Usuario(_tec.Id, _usuarioTec), _tec.Id);
        var solicitud = new ObtenerQuienLeeQuery { Registro = new FiltroAperturas(_tce.Id, documento.Id) };
        var antes = (await consulta.Handle(solicitud, default))!.Registro!;
        antes.Documentos.Should().ContainSingle().Which.TitularDocumento.Should().Be("Ana Pérez");
        var apertura = antes.Aperturas.Should().ContainSingle().Which;

        ana.MarcarComoEliminado(_usuarioTec);
        await siembra.SaveChangesAsync();
        var despues = (await consulta.Handle(solicitud, default))!.Registro!;
        despues.Aperturas.Should().ContainSingle().Which.Should().Be(apertura);
        despues.Documentos.Should().ContainSingle(d => d.DocumentoId == documento.Id && d.Tipo == "Formación PRL")
            .Which.TitularDocumento.Should().BeNull();
    }

    /// <summary>
    /// B-09b, ronda 1: el panorama de un Tenant TEC bajo el runtime no muestra nada de otro Tenant TEC. OTRO_TEC siembra su
    /// propio consentimiento, un rechazo del par con TCE y una revocación de TCE; TEC sigue viendo a TCE confirmado, sin
    /// revocar y leyendo, con su propio consentimiento. OTRO_TEC ve a TCE solo por su revocación, sin contratos ni nombre.
    /// </summary>
    [Fact]
    public async Task El_panorama_bajo_el_runtime_no_mezcla_lo_de_otro_Tenant_TEC()
    {
        await SembrarPropiaDelOtroTecAsync();
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, (c, u, t) => Dar(c, u, t).Handle(SolicitudOtraEmpresa(), default)))
            .EsExitoso.Should().BeTrue();
        await using (var contexto = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            contexto.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Rechazar(_tce.Id, _usuarioOtroTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, (c, u, t) => RevocarTce(c, u, t).Handle(new RevocarLecturaTenantTceCommand(_tce.Id), default)))
            .EsExitoso.Should().BeTrue("OTRO_TEC tiene una confirmación propia del par con TCE");
        await LeeAsync("control: TCE lee de TEC y deja traza en TEC, no en OTRO_TEC");

        QuienLeeDto? deTec;
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
            deTec = await Quien(contexto, Usuario(_tec.Id, _usuarioTec), _tec.Id).Handle(new ObtenerQuienLeeQuery(), default);

        deTec.Should().NotBeNull();
        deTec!.TieneCuentaPropiaAdministradora.Should().BeTrue();
        deTec.Consentimiento!.VersionTexto.Should().Be(TextoAutorizacionUnica.Vigente.Version);
        deTec.Consentimiento.ConsentimientoId.Should().Be(await ConsentimientoVigenteAsync(),
            "aunque la versión coincida, el consentimiento del otro Tenant TEC no es el propio");
        var tceDesdeTec = deTec.TenantsTce.Should().ContainSingle().Subject;
        tceDesdeTec.TenantTceId.Should().Be(_tce.Id);
        tceDesdeTec.RevocadaEnUtc.Should().BeNull("la revocación de OTRO_TEC no es de TEC");
        tceDesdeTec.Confirmacion.Should().Be(EstadoConfirmacionPar.Confirmado, "el rechazo de OTRO_TEC no es de TEC");
        tceDesdeTec.Estado.Should().Be(EstadoLecturaTenantTce.Lee);
        tceDesdeTec.UltimaLecturaUtc.Should().NotBeNull("la lectura de TCE dejó traza en TEC, y se agrupa por el Tenant que lee");
        tceDesdeTec.Contratos.Should().ContainSingle().Which.ContratoAccesoId.Should().Be(_contrato);

        QuienLeeDto? deOtro;
        await using (var contexto = Contexto(_otroTec.Id, _usuarioOtroTec))
            deOtro = await Quien(contexto, Usuario(_otroTec.Id, _usuarioOtroTec), _otroTec.Id).Handle(new ObtenerQuienLeeQuery(), default);

        deOtro!.Consentimiento!.VersionTexto.Should().Be(TextoAutorizacionUnica.Vigente.Version);
        deOtro.Consentimiento.ConsentimientoId.Should().NotBe(deTec.Consentimiento.ConsentimientoId);
        var tceDesdeOtro = deOtro.TenantsTce.Should().ContainSingle().Subject;
        tceDesdeOtro.Contratos.Should().BeEmpty("el contrato de TCE con TEC no es de OTRO_TEC");
        tceDesdeOtro.Nombre.Should().BeNull();
        tceDesdeOtro.Estado.Should().Be(EstadoLecturaTenantTce.RevocadaPorTi);
        tceDesdeOtro.UltimaLecturaUtc.Should().BeNull("la traza de las lecturas de TEC no es de OTRO_TEC");
    }

    /// <summary>
    /// El cierre real corta la lectura aunque el fin contratado sea indefinido, y el Tenant TEC lo ve: la función y el lector
    /// reales llevan <c>FechaCierreReal</c> no nulo hasta <see cref="ObtenerQuienLeeQuery"/>, que da el contrato sin vigor y
    /// al Tenant TCE como <see cref="EstadoLecturaTenantTce.SinContratoEnVigor"/> (revisión de B-09b, PR 1).
    /// </summary>
    [Fact]
    public async Task El_cierre_real_de_ayer_sin_fin_contratado_corta_la_lectura_y_el_Tenant_TEC_lo_ve_sin_vigor()
    {
        await LeeAsync("antes del cierre, con las cuatro condiciones");
        var ayer = _hoy.AddDays(-1);

        // Lo cierra su Tenant propietario, el Tenant TCE, bajo el runtime.
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
            contrato.FechaFin.Should().BeNull("el contrato del caso no tiene fin contratado");
            contrato.Finalizar(ayer);
            await contexto.SaveChangesAsync();
        }

        await NoLeeAsync("el cierre real de ayer corta la lectura aunque no haya fin contratado");

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var vinculado = (await new LectorContratosVinculadosTecEnBase(contexto).ContratosVinculadosAsync())
                .Should().ContainSingle().Subject;
            vinculado.ContratoAccesoId.Should().Be(_contrato);
            vinculado.FechaFin.Should().BeNull();
            vinculado.FechaCierreReal.Should().Be(ayer, "la función real devuelve el cierre real, que es donde corta el gate D10");

            var quien = await Quien(contexto, Usuario(_tec.Id, _usuarioTec), _tec.Id).Handle(new ObtenerQuienLeeQuery(), default);
            var tce = quien!.TenantsTce.Should().ContainSingle().Subject;
            tce.Estado.Should().Be(EstadoLecturaTenantTce.SinContratoEnVigor);
            tce.Contratos.Should().ContainSingle().Which.EnVigor.Should().BeFalse("el cierre real ya pasó");
        }
    }

    private DarConsentimientoLecturaCommand Solicitud() =>
        new(TextoAutorizacionUnica.Vigente.Version, new EmpresaAutorizanteTec("Empresa contratista", "B10380194", _empresaTec));

    private DarConsentimientoLecturaCommand SolicitudOtraEmpresa() =>
        new(TextoAutorizacionUnica.Vigente.Version, new EmpresaAutorizanteTec("Otra Empresa contratista", "B10380236", _empresaOtroTec));

    private async Task SembrarPropiaDelOtroTecAsync()
    {
        await using var contexto = Contexto(_otroTec.Id);
        var propia = new Empresa("Otra Empresa contratista", "B10380236");
        contexto.Empresas.Add(propia);
        _empresaOtroTec = propia.Id;
        await contexto.SaveChangesAsync();
    }

    private static DarConsentimientoLecturaCommandHandler Dar(CaeManagerDbContext c, ICurrentUserService u, Guid tenant) =>
        new(new ConsentimientoLecturaRepository(c), u, TimeProvider.System, c, new PuertaQuePermite(), new SinSesionPrivilegiada(), new ActorDelUsuario(u), c,
            new TenantActualAmbiental { TenantId = tenant }, Cuentas(c, tenant), c, new TransaccionDeComando(c), c,
            new DisponibilidadAutorizacionUnica("Development", () => "true", () => null));

    private static RevocarConsentimientoLecturaCommandHandler RevocarGlobal(
        CaeManagerDbContext c, ICurrentUserService u, Guid tenant, IConsentimientoLecturaRepository? repositorio = null) =>
        new(repositorio ?? new ConsentimientoLecturaRepository(c), u, TimeProvider.System, c, new PuertaQuePermite(), c,
            new TenantActualAmbiental { TenantId = tenant }, Cuentas(c, tenant));

    private static RevocarLecturaTenantTceCommandHandler RevocarTce(CaeManagerDbContext c, ICurrentUserService u, Guid tenant) =>
        new(new ConsentimientoLecturaRepository(c), new LectorContratosVinculadosTecEnBase(c), u, TimeProvider.System, c,
            new PuertaQuePermite(), new TenantActualAmbiental { TenantId = tenant }, c, Cuentas(c, tenant));

    private static RestablecerLecturaTenantTceCommandHandler Restablecer(
        CaeManagerDbContext c, ICurrentUserService u, Guid tenant, IConsentimientoLecturaRepository? repositorio = null) =>
        new(repositorio ?? new ConsentimientoLecturaRepository(c), u, TimeProvider.System, c, new PuertaQuePermite(), c,
            new TenantActualAmbiental { TenantId = tenant }, Cuentas(c, tenant));

    private static ObtenerQuienLeeQueryHandler Quien(CaeManagerDbContext c, ICurrentUserService u, Guid tenant) =>
        new(c, new LectorContratosVinculadosTecEnBase(c), c, new DirectorioSinNombres(), u, new PuertaQuePermite(),
            new TenantActualAmbiental { TenantId = tenant }, Cuentas(c, tenant), new DisponibilidadAutorizacionUnica("Development", () => "true", () => null));

    /// <summary>El predicado real de cuenta Administrador del propio Tenant (B9-2), leído en Identity bajo la misma conexión.</summary>
    private static AdministradorDelTenantPropietarioEnBase Cuentas(CaeManagerDbContext c, Guid tenant) =>
        new(new UserManager<ApplicationUser>(
            new AlmacenUsuarios(c, new TenantActualAmbiental { TenantId = tenant }), Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(), [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
            NullLogger<UserManager<ApplicationUser>>.Instance));

    /// <param name="tenantDeLaSesion">El Tenant de origen que declara la sesión; por defecto, el Tenant activo.</param>
    private async Task<Result> EjecutarAsync(
        Guid tenant, Guid usuario, Func<CaeManagerDbContext, ICurrentUserService, Guid, Task<Result>> accion, Guid? tenantDeLaSesion = null)
    {
        await using var contexto = Contexto(tenant, usuario, tenantDeLaSesion);
        return await accion(contexto, Usuario(tenantDeLaSesion ?? tenant, usuario), tenant);
    }

    private async Task LeeAsync(string motivo)
    {
        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        (await lector.DocumentosAutorizadosAsync(_contrato)).Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa], motivo);
        (await lector.ArchivoAutorizadoAsync(_contrato, _deEmpresa)).Should().NotBeNull(motivo);
    }

    private async Task NoLeeAsync(string motivo)
    {
        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        (await lector.DocumentosAutorizadosAsync(_contrato)).Should().BeEmpty(motivo);
        (await lector.ArchivoAutorizadoAsync(_contrato, _deEmpresa)).Should().BeNull(motivo);
        (await lector.AutorizacionDelContratoAsync(_contrato)).Should().BeNull(motivo);
    }

    private async Task<List<(string Version, bool Revocado)>> ConsentimientosAsync(Guid tenant)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT "VersionTexto", "RevocadoEnUtc" IS NOT NULL FROM public."ConsentimientosLecturaDocumental" WHERE "TenantId" = @t""", conexion);
        comando.Parameters.AddWithValue("t", tenant);
        await using var lector = await comando.ExecuteReaderAsync();
        var filas = new List<(string, bool)>();
        while (await lector.ReadAsync())
            filas.Add((lector.GetString(0), lector.GetBoolean(1)));
        return filas;
    }

    private async Task<long> RevocacionesAsync(Guid tenant)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT count(*) FROM public."RevocacionesLecturaTenantTce" WHERE "TenantId" = @t""", conexion);
        comando.Parameters.AddWithValue("t", tenant);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private static ICurrentUserService Usuario(Guid tenant, Guid usuario) =>
        new CurrentUserServiceFalso(usuario, Roles.Administrador, tenantOrigenId: tenant);

    private static ProductoContratado LineaInboundVigente() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        Pagador, TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado. Con
    // propietarioFirmado: identidad propietaria con el contexto firmado del usuario, para llamar a funciones de lectura
    // Inbound sobre las que el runtime aún no tiene EXECUTE (como LecturaInboundBajoRuntimeTests).
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, Guid? tenantDeLaSesion = null, bool propietarioFirmado = false,
        PerdidaDeRespuestaDelCommit? perdida = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? Usuario(tenantDeLaSesion ?? tenantId, id) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null || propietarioFirmado ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null) n.EnableRetryOnFailure(1);
            });
        if (perdida is not null) opciones.AddInterceptors(perdida);
        // Antes del sellado, como en la aplicación: las filas de auditoría también llevan el Tenant.
        if (usuario is { } actor)
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(actor))));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>La capacidad ParticipanteTec la prueban <c>ConsentimientoLecturaHandlersTests</c>; aquí se prueba la base.</summary>
    private sealed class PuertaQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    /// <summary>El nombre de quien consintió no es lo que se prueba aquí: el directorio no resuelve ninguno.</summary>
    private sealed class DirectorioSinNombres : IDirectorioUsuariosService
    {
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid id, CancellationToken ct = default) => Task.FromResult<Guid?>(null);
        public Task<bool> EsVisibleEnTenantActualAsync(Guid id, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
        public Task<bool> EsCuentaActivaConRolAsync(Guid id, Guid tenant, string rol, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(Guid tenant, string rol, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
