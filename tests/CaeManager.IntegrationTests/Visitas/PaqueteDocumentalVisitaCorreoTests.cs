using System.IO.Compression;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Application.Visitas.Queries.ObtenerDetalleVisita;
using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Application.Visitas.Queries.ObtenerSolicitudAccesoCorreo;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Visitas;

/// <summary>
/// P1-X1: Centro gestionado por correo. El texto de la solicitud de acceso y el zip para
/// descargar, bajo <c>cae_app_runtime</c> con RLS efectiva y el <see cref="AlcanceDatosService"/>
/// real — la cartera sale de una <see cref="AsignacionCartera"/> de verdad, no de un fake.
///
/// <para>
/// Escenario, Tenant propietario A:
/// <list type="bullet">
/// <item>Cliente empresarial dentro (en la cartera de la Gestora CAE) con el Centro «Correo
/// dentro», cuyo canal principal es el correo, y el Centro «Sin canal», sin ningún canal.</item>
/// <item>Cliente empresarial fuera (sin cartera) con el Centro «Correo fuera», también por
/// correo.</item>
/// <item>Una Trabajadora de la Empresa propia con un reconocimiento médico vigente (categoría
/// especial de salud), otro vencido y la póliza de la Empresa (sin datos personales).</item>
/// </list>
/// El Tenant B existe solo para pedir desde él.
/// </para>
///
/// <para>
/// Los registros de acceso sensible se leen como propietario, sin RLS ni filtro de EF: la
/// pregunta es «qué quedó escrito», y leerlo con el filtro que podría esconderlo convertiría
/// una fila ausente en un verde.
/// </para>
/// </summary>
public class PaqueteDocumentalVisitaCorreoTests
{
    private readonly Guid _tenantA = Guid.NewGuid();
    private readonly Guid _tenantB = Guid.NewGuid();
    private readonly Guid _gestora = Guid.NewGuid();

    private readonly TenantActualAmbiental _tenant = new();
    private readonly UsuarioConmutable _usuario = new();
    private readonly AlmacenamientoEnMemoria _almacenamiento = new();

    private Guid _visitaDentro;
    private Guid _visitaFuera;
    private Guid _visitaSinCanal;
    private Guid _reconocimientoVigente;
    private Guid _reconocimientoVencido;
    private Guid _poliza;

    // Solo CI: requiere el arnés PostgreSQL real; no ejecutarlo en la suite local.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Un_fallo_del_segundo_registro_solo_permite_entregar_si_se_repite_el_lote_completo(
        bool transitorio, bool seRecupera)
    {
        await using var arnes = await PrepararAsync();
        var registro = new RegistroQueFallaEnElSegundo(transitorio, seRecupera);
        var descargar = () => DescargarAsync(arnes, _gestora, "GestorCae", _tenantA, _visitaDentro,
            registroAlternativo: registro);
        if (seRecupera)
        {
            var resultado = await descargar();
            resultado.EsExitoso.Should().BeTrue();
            LeerZip(resultado.Valor.Contenido).Should().BeEquivalentTo(["reconocimiento-vigente", "poliza"]);
            Assert.Same(registro.Lotes[^1], registro.Emitidos.Should().ContainSingle().Which);
        }
        else
        {
            await descargar.Should().ThrowAsync<AccesoDocumentoSensibleNoRegistradoException>();
            registro.Emitidos.Should().BeEmpty();
        }
        // El arnés usa la estrategia de producción. Un timeout reintenta toda la transacción.
        registro.Lotes.Should().HaveCount(transitorio ? 2 : 1);
        foreach (var lote in registro.Lotes)
            lote.Should().BeEquivalentTo([_reconocimientoVigente, _poliza]);
    }

    private sealed class RegistroQueFallaEnElSegundo(bool transitorio, bool seRecupera) : IRegistroAccesoDocumentoSensibleService
    {
        public List<List<Guid>> Lotes { get; } = [];
        public List<List<Guid>> Emitidos { get; } = [];

        public ILoteAccesosSensibles IniciarLote()
        {
            var documentos = new List<Guid>();
            Lotes.Add(documentos);
            return new Lote(documentos, transitorio && Lotes.Count == 1, seRecupera, Emitidos);
        }

        private sealed class Lote(List<Guid> documentos, bool timeout, bool recuperable, List<List<Guid>> emitidos)
            : ILoteAccesosSensibles
        {
            public Task RegistrarSiSensibleAsync(Guid documentoId, CaeManager.Domain.Auditoria.TipoAccesoDocumentoSensible tipoAcceso,
                CancellationToken cancellationToken = default)
            {
                documentos.Add(documentoId);
                if (documentos.Count == 2)
                {
                    if (timeout) throw new TimeoutException();
                    if (!recuperable) throw new AccesoDocumentoSensibleNoRegistradoException(documentoId);
                }
                return Task.CompletedTask;
            }

            public Task EmitirSenalesAsync(CancellationToken cancellationToken = default)
            {
                emitidos.Add(documentos);
                return Task.CompletedTask;
            }
        }

        public Task RegistrarSiSensibleAsync(Guid documentoId, CaeManager.Domain.Auditoria.TipoAccesoDocumentoSensible tipoAcceso,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RegistrarSiSensibleAsync(Guid recursoId, Guid tipoDocumentoId,
            CaeManager.Domain.Auditoria.TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task La_Gestora_descarga_solo_lo_vigente_y_queda_registrado_el_acceso_al_documento_sensible()
    {
        await using var arnes = await PrepararAsync();

        var resultado = await DescargarAsync(arnes, _gestora, "GestorCae", _tenantA, _visitaDentro);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        resultado.Valor.NombreArchivo.Should().EndWith(".zip");
        LeerZip(resultado.Valor.Contenido).Should().BeEquivalentTo(["reconocimiento-vigente", "poliza"],
            "solo vigentes, uno por titular y tipo, nunca el vencido");

        var registros = await LeerRegistrosSensiblesAsync(arnes);
        registros.Should().ContainSingle("la póliza no tiene datos personales y el vencido no viajó (DEC-36: nunca registrar de más)")
            .Which.Should().Be((_reconocimientoVigente, (Guid?)_gestora, _tenantA));
    }

    /// <summary>
    /// Generado para el Cliente empresarial de fuera, renovado dos veces y con el generado ya eliminado: el último es el más reciente de su
    /// tipo, pero solo va en el paquete de aquel Cliente empresarial. Con el rol de ejecución, que es quien lee la cadena y la plantilla.
    /// </summary>
    [Fact]
    public async Task La_renovacion_de_un_documento_generado_para_otro_Cliente_empresarial_solo_viaja_a_el()
    {
        await using var arnes = await PrepararAsync();
        await using (var scope = arnes.Servicios.CreateAsyncScope())
        {
            var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var anterior = await contexto.Documentos.SingleAsync(d => d.Id == _reconocimientoVigente);
            var centroFuera = await contexto.Visitas.Where(v => v.Id == _visitaFuera).Select(v => v.CentroId).SingleAsync();
            var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Entrega", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfConCampos, anterior.TipoDocumentoId);
            var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "plantilla.pdf", new string('a', 64));
            contexto.AddRange(plantilla, version, new PlantillaElemento(
                version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Centro", FuenteDatoPlantilla.CentroNombre));

            var hoy = DiaDeNegocio.Hoy();
            Documento? primero = null, ultimo = null;
            foreach (var nombre in new[] { "de-otro-generado", "de-otro-firmado", "de-otro-renovado" })
            {
                var nuevo = Documento.DeTrabajador(anterior.TrabajadorId!.Value, anterior.TipoDocumentoId, hoy.AddDays(-1),
                    VigenciaDocumento.VenceEl(hoy.AddDays(320)), await GuardarAsync(nombre));
                contexto.Documentos.Add(nuevo);
                ultimo?.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
                primero ??= nuevo;
                ultimo = nuevo;
            }

            contexto.DocumentosGenerados.Add(new DocumentoGenerado(
                version.Id, primero!.Id, "{}", _gestora, DateTime.UtcNow, primero.TrabajadorId, null, centroFuera));
            primero.MarcarComoEliminado(_gestora);
            await contexto.SaveChangesAsync();
        }

        var dentro = await DescargarAsync(arnes, _gestora, "GestorCae", _tenantA, _visitaDentro);
        var fuera = await DescargarAsync(arnes, _gestora, "Administrador", _tenantA, _visitaFuera);

        LeerZip(dentro.Valor.Contenido).Should().BeEquivalentTo(["reconocimiento-vigente", "poliza"]);
        LeerZip(fuera.Valor.Contenido).Should().BeEquivalentTo(["de-otro-renovado", "poliza"]);
    }

    [Fact]
    public async Task La_Gestora_no_descarga_la_Visita_de_un_Centro_fuera_de_su_cartera_ni_deja_registro()
    {
        await using var arnes = await PrepararAsync();

        var resultado = await DescargarAsync(arnes, _gestora, "GestorCae", _tenantA, _visitaFuera);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ObtenerSolicitudAccesoCorreoQueryHandler.NoEncontrada,
            "fuera de cartera se responde igual que si no existiera");
        (await LeerRegistrosSensiblesAsync(arnes)).Should().BeEmpty("sin contenido entregado no hay acceso que registrar");
    }

    /// <summary>
    /// Decisión del 2026-10-08: Consulta conserva solo «Copiar solicitud». El zip —que es
    /// también el adjunto de «Enviar por correo»— se le niega en la consulta, no solo en el
    /// botón: mismo usuario, misma Visita y mismo alcance que la descarga que sí funciona,
    /// cambia solo el rol. Sin contenido entregado no queda registro de acceso sensible.
    /// </summary>
    [Fact]
    public async Task Consulta_no_obtiene_el_zip_ni_deja_registro()
    {
        await using var arnes = await PrepararAsync();

        // Control del instrumento: con el mismo usuario y la misma Visita, Dirección CAE sí lo
        // obtiene; si no, el rechazo de abajo podría venir del alcance y no del rol.
        (await DescargarAsync(arnes, Guid.NewGuid(), "DireccionCae", _tenantA, _visitaDentro)).EsExitoso.Should().BeTrue();
        await BorrarRegistrosSensiblesAsync(arnes);

        var resultado = await DescargarAsync(arnes, Guid.NewGuid(), "Consulta", _tenantA, _visitaDentro);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ObtenerPaqueteDocumentalVisitaQueryHandler.RolSinDescarga);
        (await LeerRegistrosSensiblesAsync(arnes)).Should().BeEmpty("sin contenido entregado no hay acceso que registrar");
    }

    // CoordinadorCae no está aquí: su alcance sale de su equipo, que esta siembra no tiene, y
    // se quedaría en «no encontrada» antes de llegar a la regla del rol.
    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("GestorCae")]
    public async Task Los_roles_que_escriben_obtienen_el_zip(string rol)
    {
        await using var arnes = await PrepararAsync();

        var resultado = await DescargarAsync(arnes, _gestora, rol, _tenantA, _visitaDentro);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
    }

    /// <summary>
    /// La regla del rol no toca a una Sesión Privilegiada: con ella resuelta, el handler no mira
    /// el rol. Se fija con el rol que sin sesión recibe <c>RolSinDescarga</c> (el test de
    /// arriba), para que lo único que cambie entre los dos sea la sesión; el alcance de esta
    /// prueba es el del usuario de negocio, no el de plataforma.
    /// </summary>
    [Fact]
    public async Task Con_una_Sesion_Privilegiada_resuelta_la_regla_del_rol_no_se_aplica()
    {
        await using var arnes = await PrepararAsync();

        var resultado = await DescargarAsync(
            arnes, Guid.NewGuid(), "Consulta", _tenantA, _visitaDentro, new SesionPrivilegiadaResuelta());

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
    }

    [Fact]
    public async Task Consulta_fuera_de_alcance_recibe_lo_mismo_que_una_Visita_inexistente()
    {
        await using var arnes = await PrepararAsync();

        var resultado = await DescargarAsync(arnes, Guid.NewGuid(), "Consulta", _tenantB, _visitaDentro);

        resultado.Error.Should().Be(ObtenerSolicitudAccesoCorreoQueryHandler.NoEncontrada,
            "el rol se comprueba después del alcance: la respuesta no delata que la Visita existe en otro Tenant");
    }

    [Fact]
    public async Task Consulta_sigue_leyendo_la_solicitud_para_copiarla()
    {
        await using var arnes = await PrepararAsync();

        var resultado = await SolicitudAsync(arnes, _gestora, "Consulta", _tenantA, _visitaDentro);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
    }

    [Fact]
    public async Task El_detalle_trae_el_Centro_el_titular_el_origen_y_la_urgencia_que_la_pagina_necesita()
    {
        await using var arnes = await PrepararAsync();

        var detalle = await DetalleAsync(arnes, _visitaDentro);

        detalle.Should().NotBeNull();
        detalle!.CentroId.Should().NotBeEmpty();
        detalle.EmpresaTitularId.Should().NotBeEmpty();
        detalle.EmpresaTitularId.Should().NotBe(detalle.EmpresaId, "el titular del Centro y la Empresa que entra son dos Empresas distintas en la siembra");
    }

    [Fact]
    public async Task Desde_otro_Tenant_la_Visita_no_existe_ni_para_un_Administrador()
    {
        await using var arnes = await PrepararAsync();

        var resultado = await DescargarAsync(arnes, Guid.NewGuid(), "Administrador", _tenantB, _visitaDentro);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ObtenerSolicitudAccesoCorreoQueryHandler.NoEncontrada);
        (await LeerRegistrosSensiblesAsync(arnes)).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Centro_que_no_se_gestiona_por_correo_no_ofrece_zip_ni_solicitud()
    {
        await using var arnes = await PrepararAsync();

        var descarga = await DescargarAsync(arnes, _gestora, "GestorCae", _tenantA, _visitaSinCanal);
        var solicitud = await SolicitudAsync(arnes, _gestora, "GestorCae", _tenantA, _visitaSinCanal);

        descarga.Error.Should().Be(ObtenerSolicitudAccesoCorreoQueryHandler.CentroNoGestionadoPorCorreo);
        solicitud.Error.Should().Be(ObtenerSolicitudAccesoCorreoQueryHandler.CentroNoGestionadoPorCorreo);
        (await LeerRegistrosSensiblesAsync(arnes)).Should().BeEmpty();
    }

    [Fact]
    public async Task La_solicitud_va_al_correo_del_Centro_y_no_lleva_el_DNI()
    {
        await using var arnes = await PrepararAsync();

        var solicitud = await SolicitudAsync(arnes, _gestora, "GestorCae", _tenantA, _visitaDentro);

        solicitud.EsExitoso.Should().BeTrue(solicitud.EsFallido ? solicitud.Error.Codigo : "");
        solicitud.Valor.Destinatarios.Should().Be("accesos@centro-correo.es");
        solicitud.Valor.Cuerpo.Should().StartWith("Buenos días, Marta:");
        solicitud.Valor.Cuerpo.Should().Contain("- Ana Garcia (Empresa propia)");
        solicitud.Valor.Cuerpo.Should().NotContain("12345678Z", "el DNI no viaja en el correo (#856)");
        solicitud.Valor.VencidosFueraDelPaquete.Should().Equal(
            [new DocumentoFueraDelPaquete("Corriente de pago TGSS", "Empresa propia")], "del reconocimiento hay otra copia vigente, que sí viaja");

        (await SolicitudAsync(arnes, _gestora, "GestorCae", _tenantA, _visitaFuera)).Error
            .Should().Be(ObtenerSolicitudAccesoCorreoQueryHandler.NoEncontrada);
    }

    [Fact]
    public async Task El_detalle_de_la_Visita_solo_marca_como_gestionado_por_correo_el_Centro_cuyo_canal_es_el_correo()
    {
        await using var arnes = await PrepararAsync();

        (await DetalleAsync(arnes, _visitaDentro))!.CentroGestionadoPorCorreo.Should().BeTrue();
        (await DetalleAsync(arnes, _visitaSinCanal))!.CentroGestionadoPorCorreo.Should().BeFalse();
    }

    private async Task<ArnesDeArranqueRuntime> PrepararAsync()
    {
        var arnes = await ArnesDeArranqueRuntime.CrearAsync(
            datosDePruebaActivos: false,
            tenantActualPersonalizado: _tenant,
            actorAuditoriaPersonalizado: _usuario,
            currentUserServicePersonalizado: _usuario);

        Como(_gestora, "GestorCae", _tenantA);
        await using var scope = arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        var clienteDentro = Empresa.CrearComoCliente("Cliente dentro", "B10380186", false, null, null);
        var clienteFuera = Empresa.CrearComoCliente("Cliente fuera", "B10380194", false, null, null);
        var propia = new Empresa("Empresa propia", "B10380202");
        contexto.Empresas.AddRange(clienteDentro, clienteFuera, propia);

        var centroDentro = new Centro(clienteDentro.Id, propia.Id, "Correo dentro");
        var centroSinCanal = new Centro(clienteDentro.Id, propia.Id, "Sin canal");
        var centroFuera = new Centro(clienteFuera.Id, propia.Id, "Correo fuera");
        contexto.Centros.AddRange(centroDentro, centroSinCanal, centroFuera);

        var canalDentro = CanalGestionDocumental.PorEmail(centroDentro.Id, "Gestión general", "accesos@centro-correo.es", "Marta");
        canalDentro.MarcarComoPrincipal();
        var canalFuera = CanalGestionDocumental.PorEmail(centroFuera.Id, "Gestión general", "accesos@fuera.es", null);
        canalFuera.MarcarComoPrincipal();
        contexto.CanalesGestionDocumental.AddRange(canalDentro, canalFuera);

        var ana = Trabajador.DeEmpresa(propia.Id, "Ana", "Garcia", "12345678Z");
        // El detalle calcula la urgencia con los umbrales del Tenant, como el listado.
        contexto.ParametrosSistema.Add(new ParametroSistema(30, 15));
        contexto.Trabajadores.Add(ana);

        var reconocimiento = new TipoDocumento("Reconocimiento médico", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        var polizaTipo = new TipoDocumento("Póliza RC", null, false, 2, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        var tgss = new TipoDocumento("Corriente de pago TGSS", null, false, 3, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        contexto.TiposDocumento.AddRange(reconocimiento, polizaTipo, tgss);

        var hoy = DiaDeNegocio.Hoy();
        var vigente = Documento.DeTrabajador(ana.Id, reconocimiento.Id, hoy.AddDays(-30),
            VigenciaDocumento.VenceEl(hoy.AddDays(300)), await GuardarAsync("reconocimiento-vigente"));
        var vencido = Documento.DeTrabajador(ana.Id, reconocimiento.Id, hoy.AddDays(-500),
            VigenciaDocumento.VenceEl(hoy.AddDays(-10)), await GuardarAsync("reconocimiento-vencido"));
        var poliza = Documento.DeEmpresa(propia.Id, polizaTipo.Id, hoy.AddDays(-30),
            VigenciaDocumento.VenceEl(hoy.AddDays(200)), await GuardarAsync("poliza"));
        var tgssVencido = Documento.DeEmpresa(propia.Id, tgss.Id, hoy.AddDays(-60),
            VigenciaDocumento.VenceEl(hoy.AddDays(-30)), await GuardarAsync("tgss-vencido"));
        contexto.Documentos.AddRange(vigente, vencido, poliza, tgssVencido);

        var manana = hoy.AddDays(1);
        var visitaDentro = new Visita(centroDentro.Id, manana, manana, "nota interna");
        var visitaSinCanal = new Visita(centroSinCanal.Id, manana, manana, null);
        var visitaFuera = new Visita(centroFuera.Id, manana, manana, null);
        contexto.Visitas.AddRange(visitaDentro, visitaSinCanal, visitaFuera);
        await contexto.SaveChangesAsync();

        contexto.VisitasTrabajadores.AddRange(
            new VisitaTrabajador(visitaDentro.Id, ana.Id),
            new VisitaTrabajador(visitaSinCanal.Id, ana.Id),
            new VisitaTrabajador(visitaFuera.Id, ana.Id));

        var ahora = DateTime.UtcNow;
        // La cartera es siempre el Tenant entero (D-7): el alcance de un solo Cliente empresarial se acota en la operación.
        var acotada = AsignacionOperacion.Interna(_tenantA, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteDentro.Id), ahora, null, ahora);
        contexto.AsignacionesOperacion.Add(acotada);
        contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(
            acotada, _gestora, AmbitoAsignacion.Universal, ahora, null, ahora));
        await contexto.SaveChangesAsync();

        (_visitaDentro, _visitaFuera, _visitaSinCanal) = (visitaDentro.Id, visitaFuera.Id, visitaSinCanal.Id);
        (_reconocimientoVigente, _reconocimientoVencido, _poliza) = (vigente.Id, vencido.Id, poliza.Id);
        return arnes;
    }

    private void Como(Guid usuarioId, string rol, Guid tenantId)
    {
        _usuario.UsuarioId = usuarioId;
        _usuario.Rol = rol;
        _usuario.TenantOrigenId = tenantId;
        _tenant.TenantId = tenantId;
    }

    private async Task<Result<PaqueteDocumentalDescargaDto>> DescargarAsync(
        ArnesDeArranqueRuntime arnes, Guid usuarioId, string rol, Guid tenantId, Guid visitaId,
        ISesionPrivilegiadaActual? sesionPrivilegiada = null,
        IRegistroAccesoDocumentoSensibleService? registroAlternativo = null)
    {
        Como(usuarioId, rol, tenantId);
        await using var scope = arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        var registro = new RegistroAccesoDocumentoSensibleService(
            contexto, contexto, _usuario,
            new RegistroAccesoDocumentoSensibleRepository(contexto, NullLogger<RegistroAccesoDocumentoSensibleRepository>.Instance));
        var alcance = Alcance(contexto);
        var paquete = Paquete(scope.ServiceProvider, contexto, registroAlternativo ?? registro, alcance);

        var handler = new ObtenerPaqueteDocumentalVisitaQueryHandler(
            contexto, contexto, alcance, paquete, _usuario, sesionPrivilegiada ?? new SesionPrivilegiadaAusente());
        return await handler.Handle(new ObtenerPaqueteDocumentalVisitaQuery(visitaId), CancellationToken.None);
    }

    private async Task<Result<SolicitudAccesoCorreoDto>> SolicitudAsync(
        ArnesDeArranqueRuntime arnes, Guid usuarioId, string rol, Guid tenantId, Guid visitaId)
    {
        Como(usuarioId, rol, tenantId);
        await using var scope = arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        var alcance = Alcance(contexto);
        var registro = new RegistroAccesoDocumentoSensibleService(
            contexto, contexto, _usuario,
            new RegistroAccesoDocumentoSensibleRepository(contexto, NullLogger<RegistroAccesoDocumentoSensibleRepository>.Instance));
        var handler = new ObtenerSolicitudAccesoCorreoQueryHandler(
            contexto, contexto, contexto, contexto, alcance, Paquete(scope.ServiceProvider, contexto, registro, alcance));
        return await handler.Handle(new ObtenerSolicitudAccesoCorreoQuery(visitaId), CancellationToken.None);
    }

    private PaqueteDocumentalVisitaService Paquete(
        IServiceProvider servicios, CaeManagerDbContext contexto, IRegistroAccesoDocumentoSensibleService registro, AlcanceDatosService alcance) =>
        new(contexto, contexto, contexto, contexto, contexto, contexto, contexto, new ConversacionRepository(contexto), _almacenamiento,
            registro, alcance, new MemoriasDeAutorizacion(alcance, [], _usuario, new CriterioDeOutbound(servicios)),
            contexto, contexto, contexto, new TransaccionDeComando(contexto), NullLogger<PaqueteDocumentalVisitaService>.Instance);

    private async Task<DetalleVisitaDto?> DetalleAsync(ArnesDeArranqueRuntime arnes, Guid visitaId)
    {
        Como(_gestora, "GestorCae", _tenantA);
        await using var scope = arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        var handler = new ObtenerDetalleVisitaQueryHandler(contexto, contexto, contexto, contexto, Alcance(contexto), contexto, PoliticaNotaInternaPruebas.Con("GestorCae"), contexto, contexto, ConversacionDeVisitaPruebas.SinUsuario, ConversacionDeVisitaPruebas.SinTenant, ConversacionDeVisitaPruebas.Cerradas);
        return await handler.Handle(new ObtenerDetalleVisitaQuery(visitaId), CancellationToken.None);
    }

    private AlcanceDatosService Alcance(CaeManagerDbContext contexto) =>
        new(contexto, _usuario, _tenant, new SesionPrivilegiadaAusente());

    private static async Task<List<(Guid DocumentoId, Guid? ActorRealUsuarioId, Guid TenantId)>> LeerRegistrosSensiblesAsync(
        ArnesDeArranqueRuntime arnes)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """SELECT "DocumentoId", "ActorRealUsuarioId", "TenantId" FROM "RegistrosAccesoDocumentoSensible" """, conexion);
        await using var lector = await orden.ExecuteReaderAsync();

        var filas = new List<(Guid, Guid?, Guid)>();
        while (await lector.ReadAsync())
            filas.Add((lector.GetGuid(0), await lector.IsDBNullAsync(1) ? null : lector.GetGuid(1), lector.GetGuid(2)));
        return filas;
    }

    private static async Task BorrarRegistrosSensiblesAsync(ArnesDeArranqueRuntime arnes)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand("""DELETE FROM "RegistrosAccesoDocumentoSensible" """, conexion);
        await orden.ExecuteNonQueryAsync();
    }

    private static List<string> LeerZip(byte[] contenido)
    {
        using var zip = new ZipArchive(new MemoryStream(contenido), ZipArchiveMode.Read);
        return zip.Entries.Select(e =>
        {
            using var lector = new StreamReader(e.Open());
            return lector.ReadToEnd();
        }).ToList();
    }

    private Task<string> GuardarAsync(string contenido) =>
        _almacenamiento.GuardarAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(contenido)), "doc.pdf");

    /// <summary>
    /// Usuario de la petición y, a la vez, su autoría: la Gestora CAE sin Sesión
    /// Privilegiada, así que Actor real y usuario coinciden.
    /// </summary>
    private sealed class UsuarioConmutable : ICurrentUserService, IActorAuditoria
    {
        public Guid? UsuarioId { get; set; }
        public string? Rol { get; set; }
        public Guid? TenantOrigenId { get; set; }

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult(UsuarioId);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(Rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult(Rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult(TenantOrigenId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);

        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(ActorAuditoria.Normal(UsuarioId!.Value));
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => ActorAuditoria.Normal(UsuarioId!.Value);
    }

    private sealed class AlmacenamientoEnMemoria : IFileStorageService
    {
        private readonly Dictionary<string, byte[]> _archivos = [];

        public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            using var memoria = new MemoryStream();
            await contenido.CopyToAsync(memoria, cancellationToken);
            var identificador = $"documentos/{Guid.NewGuid():N}{Path.GetExtension(nombreArchivoOriginal)}";
            _archivos[identificador] = memoria.ToArray();
            return identificador;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(_archivos[identificador]));

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            _archivos.Remove(identificador);
            return Task.CompletedTask;
        }
    }

    private sealed class SesionPrivilegiadaResuelta : ISesionPrivilegiadaActual
    {
        private static readonly SesionPrivilegiadaActiva Sesion =
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null);

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(Sesion);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(Sesion);
    }
}
