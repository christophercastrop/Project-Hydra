using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tests.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Trabajadores;
using System.Data.Common;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ConsentimientoLectura;

/// <summary>
/// Consentimiento único de lectura documental y revocación por Tenant TCE (B-09b, PR 1). Solo los da, revoca y restablece
/// una cuenta Administrador del propio Tenant TEC (B9-2, Chris, 2026-12-03): con la puerta real
/// <see cref="AutorizacionInbound"/>, el Gestor CAE, Consulta, el papel Inbound y una Sesión Privilegiada de Soporte
/// TALVEG (sin papel ni rol de negocio) se quedan en ParticipanteTec; con una puerta que deja pasar, un rol que no es
/// Administrador se queda en <see cref="AutorizacionLecturaAutoridad.SoloAdministrador"/>; y el Administrador de un
/// Operador CAE externo que opera el Tenant, en <see cref="AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia"/>.
/// Ninguno guarda nada.
/// </summary>
public partial class ConsentimientoLecturaHandlersTests
{
    private const string Administrador = "Administrador";

    private readonly Guid _tenantPropio = Guid.NewGuid();
    private readonly Guid _tenantTce = Guid.NewGuid();
    private readonly Guid _otroTce = Guid.NewGuid();
    private readonly RepositorioFalso _repositorio = new();
    private readonly LectorFalso _lector = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly DescarteCambiosPendientesFalso _descarte = new();
    private readonly AdministradoresDelTenantFalsos _cuentas = new();
    private readonly List<Trabajador> _trabajadores = [];

    public ConsentimientoLecturaHandlersTests() =>
        _lector.Contratos.Add(new ContratoVinculadoTecDto(Guid.NewGuid(), _tenantTce, "Cliente S.A.", Guid.NewGuid(), "Planta",
            "Activo", new DateOnly(2026, 1, 1), null, null));

    /// <summary>El Administrador del Tenant TEC: rol efectivo Administrador y cuenta Administrador del propio Tenant en la base.</summary>
    private UsuarioConPapel Admin()
    {
        var usuarioId = Guid.NewGuid();
        _cuentas.Con(usuarioId, _tenantPropio);
        return new UsuarioConPapel(usuarioId, Administrador, PapelActivo.TenantDeOrigen, _tenantPropio);
    }

    /// <summary>
    /// El Administrador de un Operador CAE externo que opera el Tenant TEC, por Asignación de Operación Outbound o con
    /// encargo pleno: rol efectivo Administrador y la capacidad ParticipanteTec, pero su cuenta es Administrador de otro
    /// Tenant (B9-2).
    /// </summary>
    private UsuarioConPapel AdministradorDeOperadorCaeExterno(PapelActivo papel)
    {
        var usuarioId = Guid.NewGuid();
        var tenantOperador = Guid.NewGuid();
        _cuentas.Con(usuarioId, tenantOperador);
        return new UsuarioConPapel(usuarioId, Administrador, papel, tenantOperador);
    }

    // ── Autoridad ─────────────────────────────────────────────────────────────────────

    public static TheoryData<string?, PapelActivo> QuienesNoTienenParticipanteTec => new()
    {
        { "GestorCae", PapelActivo.TenantDeOrigen },
        { "Consulta", PapelActivo.TenantDeOrigen },
        { "Cliente", PapelActivo.TenantDeOrigen },
        { "ControlAcceso", PapelActivo.TenantDeOrigen },
        { Administrador, PapelActivo.Inbound },
        // Una Asignación de Operación que ya no autoriza no deja hacer nada, tampoco al Administrador.
        { Administrador, PapelActivo.OperacionQueYaNoAutoriza },
        // Sesión Privilegiada de Soporte TALVEG: el plano 3 no tiene papel ni rol de negocio.
        { null, PapelActivo.SinPapel },
    };

    [Theory]
    [MemberData(nameof(QuienesNoTienenParticipanteTec))]
    public async Task Sin_ParticipanteTec_nadie_da_revoca_ni_restablece_y_no_se_guarda_nada(string? rol, PapelActivo papel)
    {
        PrepararRevocacionVigente(_otroTce);
        var consentimiento = PrepararConsentimiento();
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, papel);
        var puerta = new AutorizacionInbound(usuario);

        foreach (var resultado in await EjecutarTodosAsync(usuario, puerta))
            resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);

        AssertSinCambios(consentimiento);
        (await Quien(usuario, puerta).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None)).Should().BeNull();
        _lector.Llamadas.Should().Be(0, "quien no puede revocar ni ver el panorama tampoco sondea con qué Tenants hay contratos");
        _lector.LlamadasParticipacion.Should().Be(0, "ni qué contratos dan lectura hoy");
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("DireccionCae")]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData("ControlAcceso")]
    [InlineData(null)]
    public async Task Con_la_capacidad_pero_sin_rol_Administrador_tampoco_y_no_se_guarda_nada(string? rol)
    {
        PrepararRevocacionVigente(_otroTce);
        var consentimiento = PrepararConsentimiento();
        var usuario = new UsuarioConPapel(Guid.NewGuid(), rol, PapelActivo.TenantDeOrigen);
        var puerta = new AutorizacionInboundQuePermite();

        foreach (var resultado in await EjecutarTodosAsync(usuario, puerta))
            resultado.Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo);

        AssertSinCambios(consentimiento);
        (await Quien(usuario, puerta).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None)).Should().BeNull();
        _lector.Llamadas.Should().Be(0, "el rol se mira antes de leer nada");
        _lector.LlamadasParticipacion.Should().Be(0, "el rol se mira antes de leer nada");
    }

    [Fact]
    public void La_version_no_puede_aprobarse_con_funciones_pendientes()
    {
        // Mutante: cambiar solo aprobado a true mientras el texto promete funciones pendientes.
        var texto = TextoAutorizacionUnica.Vigente;
        (texto.Aprobado && !texto.PendientesParaAprobar.IsEmpty).Should().BeFalse(
            "antes de aprobar {0} deben resolverse estos pendientes: {1}", texto.Version, string.Join("; ", texto.PendientesParaAprobar));
    }

    [Fact]
    public void La_version_fija_el_texto_completo_incluida_la_informacion_enlazada()
    {
        // Mutante: cambiar una palabra del apartado 3 o de la casilla conservando la versión.
        var texto = TextoAutorizacionUnica.Vigente;
        string[] partes =
        [
            texto.Titulo, texto.Introduccion, .. texto.Puntos, texto.Aviso, texto.MasInformacion,
            texto.CasillaInicio, texto.Enlace, texto.CasillaFin, texto.Boton, texto.Confirmacion,
            texto.TituloInformacion, .. texto.Informacion,
        ];
        var contenido = string.Join("\n", partes);
        contenido.Should().NotContainAny("[REVISAR", "[VERIFICAR", "[DECISIÓN", "{{", "}}", "consentimiento");
        var huella = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(contenido));
        // Una redacción nueva añade su línea; las anteriores no se tocan, porque hay permisos guardados con ellas.
        var publicadas = new Dictionary<string, string>
        {
            ["AU-TEC 0.1"] = "20E28191411ED706A03AA924B28AC00B4C661236312D4F2E4FAA242C29AA8FD6",
            ["AU-TEC 0.2"] = "704AA8CB42E06DD5ACEF0FE8359537F403D8EB0D5A3049CF08AC1BD4D4B8B142",
        };
        publicadas.Values.Should().OnlyHaveUniqueItems();
        (texto.Version, Convert.ToHexString(huella)).Should().Be(("AU-TEC 0.2", publicadas["AU-TEC 0.2"]));
    }

    [Theory]
    [InlineData("Development", null, null)]
    [InlineData("Development", "false", null)]
    [InlineData("Development", "1", null)]
    [InlineData("Development", "true ", null)]
    [InlineData("Development", "true", "produccion")]
    [InlineData("Staging", null, null)]
    [InlineData("Staging", "true", null)]
    [InlineData("Otro", "true", null)]
    // Staging y producción arrancan como Production. Sin las dos señales, o con una que no es exactamente la de staging, cerrada.
    [InlineData("Production", null, null)]
    [InlineData("Production", "true", null)]
    [InlineData("Production", null, "staging")]
    [InlineData("Production", "false", "staging")]
    [InlineData("Production", "1", "staging")]
    [InlineData("Production", "true", "")]
    [InlineData("Production", "true", "Staging")]
    [InlineData("Production", "true", " staging")]
    [InlineData("Production", "true", "staging-2")]
    [InlineData("Production", "true", "produccion")]
    [InlineData(null, null, null)]
    public async Task Borrador_cerrado_en_todas_las_rutas(string? entorno, string? opcion, string? despliegue)
    {
        // Mutantes: comprobar solo en Web, habilitar por defecto, fiarse de una sola señal o aceptar un identificador parecido.
        var publicacion = entorno is null ? null : new DisponibilidadAutorizacionUnica(entorno, () => opcion, () => despliegue);
        var admin = Admin();
        var panorama = await Quien(admin, new AutorizacionInboundQuePermite(), publicacion: publicacion)
            .Handle(new ObtenerQuienLeeQuery(), default);
        panorama!.Autorizante.Should().BeNull();
        panorama.DatosEmpresaIncompletos.Should().BeFalse();

        var resultado = await CrearConcesion(admin, publicacion)
            .Handle(Solicitud(), default);
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.NoDisponible.Codigo);
        (await Continuar(admin, publicacion).Handle(Continuacion(), default))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.NoDisponible.Codigo);
        (await PrimerAcceso(admin, publicacion).Handle(new(), default)).Should().BeNull();
        _repositorio.Consentimientos.Should().BeEmpty();
        _repositorio.Continuaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("Production", "staging")]
    [InlineData("Development", null)]
    [InlineData("Development", "staging")]
    public void Con_las_dos_senales_de_staging_o_en_Development_esta_disponible(string entorno, string? despliegue) =>
        new DisponibilidadAutorizacionUnica(entorno, () => "true", () => despliegue).Disponible.Should().BeTrue();

    [Fact]
    public async Task No_se_ofrece_la_concesion_con_identificacion_incompleta_o_ambigua()
    {
        // Mutantes: sustituir el CIF por vacío o elegir la primera de dos Empresas propias.
        var consulta = Quien(Admin(), new AutorizacionInboundQuePermite(), publicacion: Habilitada);
        _repositorio.Propias.Clear();
        var sinEmpresa = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        sinEmpresa!.Autorizante.Should().BeNull();
        sinEmpresa.DatosEmpresaIncompletos.Should().BeTrue();
        var cerrada = await Quien(Admin(), new AutorizacionInboundQuePermite(), publicacion: null)
            .Handle(new ObtenerQuienLeeQuery(), default);
        cerrada!.Autorizante.Should().BeNull();
        cerrada.DatosEmpresaIncompletos.Should().BeFalse("sin publicación nunca se ofrecen datos para autorizar");
        _repositorio.Propias.Add(new EmpresaAutorizanteTec("Sin CIF", null, Guid.NewGuid()));
        var sinCif = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        sinCif!.Autorizante.Should().BeNull();
        sinCif.DatosEmpresaIncompletos.Should().BeTrue();
        _repositorio.Propias.Clear();
        _repositorio.Propias.Add(new EmpresaAutorizanteTec("Primera", "B10380186"));
        _repositorio.Propias.Add(new EmpresaAutorizanteTec("Segunda", "B10380194", Guid.NewGuid()));
        var dosEmpresas = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        dosEmpresas!.Autorizante.Should().BeNull();
        dosEmpresas.DatosEmpresaIncompletos.Should().BeTrue();
    }

    [Fact]
    public async Task Varias_Empresas_propias_exigen_elegir_y_revalidar_la_identidad_completa()
    {
        var otra = new EmpresaAutorizanteTec("Segunda", "B10380194", Guid.NewGuid());
        _repositorio.Propias.Add(otra);
        var admin = Admin();
        var consulta = Quien(admin, new AutorizacionInboundQuePermite(), publicacion: Habilitada);
        var panorama = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        panorama!.Autorizante.Should().BeNull();
        panorama.OpcionesAutorizantes.Should().HaveCount(2);
        panorama.DatosEmpresaIncompletos.Should().BeFalse();
        var seleccion = panorama.OpcionesAutorizantes.Single(e => e.EmpresaId == otra.EmpresaId);
        var solicitud = Solicitud() with { AutorizanteMostrada = seleccion };
        foreach (var falsa in new[] { otra, seleccion with { EmpresaId = EmpresaPropia.EmpresaId }, seleccion with { EmpresaId = Guid.Empty } })
        {
            var rechazo = await Dar(admin).Handle(solicitud with { AutorizanteMostrada = falsa }, default);
            rechazo.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.TextoCambiado.Codigo);
        }
        _repositorio.Consentimientos.Should().BeEmpty();

        (await Dar(admin).Handle(solicitud, default)).EsExitoso.Should().BeTrue();
        _repositorio.Consentimientos.Should().ContainSingle().Which.EmpresaPropiaElegidaId.Should().Be(otra.EmpresaId);
        var concedida = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        concedida!.EmpresaAutorizada.Should().Be(otra);
        concedida.PuedeConceder.Should().BeFalse();
    }

    [Fact]
    public async Task Se_relee_la_identificacion_en_la_misma_transaccion_que_el_guardado()
    {
        // Mutante: leer la Empresa propia antes de abrir la transacción o guardar después de cerrarla.
        bool EnTransaccion() => _transaccion.Ejecutadas > _transaccion.Confirmadas + _transaccion.Deshechas;
        var lecturas = 0;
        _repositorio.AlLeerPropias = () =>
        {
            EnTransaccion().Should().BeTrue();
            lecturas++;
        };
        _unitOfWork.AlGuardar = () => EnTransaccion().Should().BeTrue();
        (await Dar(Admin()).Handle(Solicitud(), default)).EsExitoso.Should().BeTrue();
        lecturas.Should().Be(1);
        _transaccion.Confirmadas.Should().Be(1);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData("identificador")]
    [InlineData("razón social")]
    [InlineData("CIF")]
    [InlineData("ninguna")]
    [InlineData("dos")]
    [InlineData("dos, una sin CIF")]
    public async Task Si_cambia_la_Empresa_propia_tras_leer_no_se_concede(string cambio)
    {
        // Mutantes: fiarse de la Query, comparar solo un campo o elegir la primera Empresa propia completa.
        var admin = Admin();
        var panorama = await Quien(admin, new AutorizacionInboundQuePermite(), publicacion: Habilitada)
            .Handle(new ObtenerQuienLeeQuery(), default);
        panorama!.Autorizante.Should().Be(EmpresaPropia);
        panorama.DatosEmpresaIncompletos.Should().BeFalse();
        var solicitud = new DarConsentimientoLecturaCommand(TextoAutorizacionUnica.Vigente.Version, panorama.Autorizante!);
        switch (cambio)
        {
            case "identificador": _repositorio.Propias[0] = EmpresaPropia with { EmpresaId = Guid.NewGuid() }; break;
            case "razón social": _repositorio.Propias[0] = EmpresaPropia with { RazonSocial = "Otra razón social" }; break;
            case "CIF": _repositorio.Propias[0] = EmpresaPropia with { Cif = "B10380194" }; break;
            case "ninguna": _repositorio.Propias.Clear(); break;
            case "dos": _repositorio.Propias.Add(new EmpresaAutorizanteTec("Segunda", "B10380194", Guid.NewGuid())); break;
            case "dos, una sin CIF": _repositorio.Propias.Add(new EmpresaAutorizanteTec("Segunda", null, Guid.NewGuid())); break;
        }

        var resultado = await Dar(admin).Handle(solicitud, default);
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.TextoCambiado.Codigo);
        _repositorio.Consentimientos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(" ", "B10380186")]
    [InlineData("Empresa propia", null)]
    [InlineData("Empresa propia", " ")]
    public async Task Una_llamada_directa_con_datos_incompletos_no_concede_aunque_coincidan(string razonSocial, string? cif)
    {
        // Mutante: comparar los datos sin exigir razón social y CIF completos.
        var empresa = new EmpresaAutorizanteTec(razonSocial, cif, EmpresaPropia.EmpresaId);
        _repositorio.Propias[0] = empresa;
        var solicitud = new DarConsentimientoLecturaCommand(TextoAutorizacionUnica.Vigente.Version, empresa);
        var resultado = await Dar(Admin()).Handle(solicitud, default);
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.TextoCambiado.Codigo);
        _repositorio.Consentimientos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Apagar_con_el_dialogo_abierto_bloquea_la_concesion()
    {
        // Mutante: cachear la opción que vio la Query.
        var opcion = "true";
        var publicacion = new DisponibilidadAutorizacionUnica("Development", () => opcion, () => null);
        var admin = Admin();
        var panorama = await Quien(admin, new AutorizacionInboundQuePermite(), publicacion: publicacion)
            .Handle(new ObtenerQuienLeeQuery(), default);
        panorama!.Autorizante.Should().Be(EmpresaPropia);
        opcion = "false";
        var resultado = await CrearConcesion(admin, publicacion)
            .Handle(Solicitud(), default);
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.NoDisponible.Codigo);
        _repositorio.Consentimientos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("AU-TEC 0.1")]
    [InlineData("AU-TEC 0.2 ")]
    [InlineData("au-tec 0.2")]
    [InlineData("siembra-demo")]
    [InlineData("siembra-volumen")]
    public async Task Una_version_distinta_obliga_a_releer_sin_guardar(string version)
    {
        // Mutante: normalizar o sustituir la versión vista por la vigente al confirmar.
        var resultado = await Dar(Admin()).Handle(new DarConsentimientoLecturaCommand(version, EmpresaPropia), default);
        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.TextoCambiado.Codigo);
        _repositorio.Consentimientos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_Administrador_del_Tenant_TEC_con_cuenta_propia_da_el_consentimiento()
    {
        var resultado = await Dar(Admin()).Handle(Solicitud(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var consentimiento = _repositorio.Consentimientos.Should().ContainSingle().Subject;
        consentimiento.VersionTexto.Should().Be(TextoAutorizacionUnica.Vigente.Version);
        consentimiento.EstaRevocado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    // B9-2 (Chris, 2026-12-03): pasa ParticipanteTec y tiene rol efectivo Administrador, pero su cuenta es de otro Tenant.
    // Outbound: Asignación de Operación; TenantDeOrigen: la vía sin papel de Operación, como el encargo pleno.
    [Theory]
    [InlineData(PapelActivo.Outbound)]
    [InlineData(PapelActivo.TenantDeOrigen)]
    public async Task El_Administrador_de_un_Operador_CAE_externo_no_da_revoca_ni_restablece_y_no_se_lee_ni_guarda_nada(PapelActivo papel)
    {
        PrepararRevocacionVigente(_otroTce);
        var consentimiento = PrepararConsentimiento();
        var usuario = AdministradorDeOperadorCaeExterno(papel);

        foreach (var resultado in await EjecutarTodosAsync(usuario, new AutorizacionInbound(usuario)))
        {
            resultado.Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia.Codigo);
            resultado.Error.Mensaje.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound");
        }

        AssertSinCambios(consentimiento);
        _lector.Llamadas.Should().Be(0, "la autoridad se mira antes de leer con qué Tenants hay contratos");

        // B9-2 habla de dar, revocar y restablecer: ver el panorama sigue con el rol efectivo Administrador.
        var panorama = await Quien(usuario, new AutorizacionInbound(usuario)).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);
        panorama.Should().NotBeNull();
        panorama!.TieneCuentaPropiaAdministradora.Should().BeFalse();
        var registro = new ObtenerQuienLeeQuery { Registro = new FiltroAperturas(_tenantTce) };
        (await Quien(usuario, new AutorizacionInbound(usuario)).Handle(registro, default)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_registro_exige_cuenta_propia_vigente_y_un_Tenant_lector_del_panorama(bool incluirOpciones)
    {
        var usuario = Admin();
        var degradada = new UsuarioConPapel(Guid.NewGuid(), Administrador, PapelActivo.TenantDeOrigen, _tenantPropio);
        var filtro = new FiltroAperturas(_tenantTce, IncluirOpciones: incluirOpciones);
        var registro = new ObtenerQuienLeeQuery { Registro = filtro };
        (await Quien(degradada, new AutorizacionInbound(degradada)).Handle(registro, default)).Should().BeNull();
        var consulta = Quien(usuario, new AutorizacionInbound(usuario));
        (await consulta.Handle(registro with { Registro = filtro with { TenantLectorId = _otroTce } }, default)).Should().BeNull();
        (await consulta.Handle(registro with { SoloEntrega = true }, default)).Should().BeNull();
        (await consulta.Handle(new ObtenerQuienLeeQuery(), default))!.Registro.Should().BeNull();
        (await consulta.Handle(registro, default))!.Registro!.Aperturas.Should().BeEmpty();
    }

    // Solo la base escribe la traza. En este doble reproducimos los campos que materializa EF.
    private Guid Anotar(Guid lector, Guid? id, DateTime momento)
    {
        var acceso = (AccesoLecturaInbound)Activator.CreateInstance(typeof(AccesoLecturaInbound), nonPublic: true)!;
        var tipo = id is null ? TipoAccesoLecturaInbound.Listado : TipoAccesoLecturaInbound.Apertura;
        typeof(AccesoLecturaInbound).GetProperty(nameof(acceso.Tipo))!.SetValue(acceso, tipo);
        typeof(AccesoLecturaInbound).GetProperty(nameof(acceso.TenantLectorId))!.SetValue(acceso, lector);
        typeof(AccesoLecturaInbound).GetProperty(nameof(acceso.DocumentoId))!.SetValue(acceso, id);
        typeof(AccesoLecturaInbound).GetProperty(nameof(acceso.MomentoUtc))!.SetValue(acceso, momento);
        _repositorio.Accesos.Add(acceso);
        return acceso.Id;
    }

    [Fact]
    public async Task Las_aperturas_se_filtran_por_lector_Documento_y_dia_peninsular_inclusivo_sin_perder_los_empates()
    {
        var documento = Guid.NewGuid();
        var otroDocumento = Guid.NewGuid();
        var dia = new DateOnly(2026, 3, 29);
        var inicio = new DateTime(2026, 3, 28, 23, 0, 0, DateTimeKind.Utc);
        var fin = inicio.AddHours(23);

        Anotar(_tenantTce, null, inicio);
        Anotar(_otroTce, documento, inicio);
        Anotar(_tenantTce, otroDocumento, inicio);
        Anotar(_tenantTce, documento, inicio.AddTicks(-1));
        Anotar(_tenantTce, documento, fin);
        var ultimo = Anotar(_tenantTce, documento, fin.AddTicks(-1));
        var empates = Enumerable.Range(0, 22).Select(_ => Anotar(_tenantTce, documento, inicio)).OrderDescending().ToList();
        var usuario = Admin();
        var consulta = Quien(usuario, new AutorizacionInbound(usuario));
        var filtro = new FiltroAperturas(_tenantTce, documento, dia, dia);
        var primera = (await consulta.Handle(new ObtenerQuienLeeQuery { Registro = filtro }, default))!.Registro!;
        primera.Documentos.Select(d => d.DocumentoId).Should().BeEquivalentTo([documento, otroDocumento]);
        primera.Siguiente.Should().NotBeNull();
        var siguiente = new ObtenerQuienLeeQuery { Registro = filtro with { DespuesDe = primera.Siguiente, IncluirOpciones = false } };
        var segunda = (await consulta.Handle(siguiente, default))!.Registro!;
        _lector.LlamadasParticipacion.Should().Be(1, "solo la primera petición calcula el panorama");
        segunda.Documentos.Select(d => d.DocumentoId).Should().Equal(documento);
        segunda.Siguiente.Should().BeNull();
        primera.Aperturas.Concat(segunda.Aperturas).Select(a => a.AccesoId).Should().Equal(empates.Prepend(ultimo));
    }

    [Fact]
    public async Task El_rol_efectivo_solo_permite_decidir_con_cuenta_administradora_activa_del_Tenant_TEC()
    {
        var propia = Admin();
        var degradada = new UsuarioConPapel(Guid.NewGuid(), Administrador, PapelActivo.TenantDeOrigen, _tenantPropio);

        var conCuenta = await Quien(propia, new AutorizacionInbound(propia)).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);
        var sinRolEnBase = await Quien(degradada, new AutorizacionInbound(degradada)).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        conCuenta!.TieneCuentaPropiaAdministradora.Should().BeTrue();
        sinRolEnBase!.TieneCuentaPropiaAdministradora.Should().BeFalse();
    }

    [Fact]
    public async Task Una_cuenta_del_Tenant_TEC_que_ya_no_es_Administrador_en_la_base_no_da_el_consentimiento_aunque_la_sesion_lo_diga()
    {
        var degradada = new UsuarioConPapel(Guid.NewGuid(), Administrador, PapelActivo.TenantDeOrigen, _tenantPropio);

        var resultado = await Dar(degradada).Handle(Solicitud(), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia.Codigo);
        _repositorio.Consentimientos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Consentimiento ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task No_hay_dos_consentimientos_sin_revocar_y_revocado_se_puede_volver_a_consentir()
    {
        var admin = Admin();
        (await Dar(admin).Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var doble = await Dar(admin).Handle(Solicitud(), CancellationToken.None);
        doble.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.YaDado.Codigo);
        _repositorio.Consentimientos.Should().ContainSingle();

        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(_repositorio.Consentimientos.Single().Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await Dar(admin).Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.Consentimientos.Should().HaveCount(2);
        _repositorio.Consentimientos.Count(c => !c.EstaRevocado).Should().Be(1);
        _unitOfWork.VecesGuardado.Should().Be(3);
    }

    [Fact]
    public async Task Revocar_el_consentimiento_sin_tenerlo_o_por_segunda_vez_falla_sin_guardar()
    {
        var admin = Admin();
        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(Guid.NewGuid()), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinConsentimiento.Codigo, "la fila vista no existe en el Tenant activo");

        var consentimiento = PrepararConsentimiento();
        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(consentimiento.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        consentimiento.EstaRevocado.Should().BeTrue();

        // E13: la fila vista existe pero ya no es la vigente, aunque ninguna la sustituya.
        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(consentimiento.Id), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    // ── Revocación por Tenant TCE ─────────────────────────────────────────────────────

    [Fact]
    public async Task Revocar_un_Tenant_TCE_sin_contrato_vinculado_falla_sin_guardar_aunque_exista()
    {
        var sinContrato = Guid.NewGuid();

        var resultado = await RevocarTce(Admin()).Handle(new RevocarLecturaTenantTceCommand(sinContrato), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinContratoVinculado.Codigo);
        _repositorio.Revocaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Revocar_y_restablecer_un_Tenant_TCE_una_vez_cada_uno()
    {
        var admin = Admin();
        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var revocacion = _repositorio.Revocaciones.Should().ContainSingle().Subject;
        revocacion.TenantTceId.Should().Be(_tenantTce);
        revocacion.EstaVigente.Should().BeTrue();

        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.LecturaYaRevocada.Codigo);
        _repositorio.Revocaciones.Should().ContainSingle();

        (await Restablecer(admin).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce, revocacion.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        revocacion.EstaVigente.Should().BeFalse();

        // E03: la revocación vista existe pero ya se restableció, aunque no haya otra vigente.
        (await Restablecer(admin).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce, revocacion.Id), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(2);

        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None)).EsExitoso.Should().BeTrue(
            "revocar de nuevo es otra fila");
        _repositorio.Revocaciones.Should().HaveCount(2);
    }

    [Fact]
    public async Task Restablecer_sin_revocacion_vigente_falla_sin_guardar()
    {
        (await Restablecer(Admin()).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce, Guid.NewGuid()), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinRevocacion.Codigo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Decisión vista (E03, E13): una petición antigua no cierra una fila escrita después ──

    public static TheoryData<bool> IdentificadorVacio => new() { false, true };

    [Theory]
    [MemberData(nameof(IdentificadorVacio))]
    public async Task Restablecer_una_revocacion_que_ya_no_es_la_vigente_no_cierra_la_nueva(bool vacio)
    {
        var admin = Admin();
        var vista = PrepararRevocacionVigente(_tenantTce);
        vista.Restablecer(Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-1));
        var nueva = PrepararRevocacionVigente(_tenantTce);

        var resultado = await Restablecer(admin).Handle(
            new RestablecerLecturaTenantTceCommand(_tenantTce, vacio ? Guid.Empty : vista.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        nueva.EstaVigente.Should().BeTrue("R2 la escribió otra petición después de que se viera R1");
        _unitOfWork.VecesGuardado.Should().Be(0);

        (await Restablecer(admin).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce, nueva.Id), CancellationToken.None))
            .EsExitoso.Should().BeTrue("con la revocación vigente identificada sí se restablece");
        nueva.EstaVigente.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(IdentificadorVacio))]
    public async Task Revocar_un_consentimiento_que_ya_no_es_el_vigente_no_revoca_el_nuevo(bool vacio)
    {
        var admin = Admin();
        var visto = PrepararConsentimiento();
        visto.Revocar(Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-1));
        var nuevo = PrepararConsentimiento();

        var resultado = await RevocarGlobal(admin).Handle(
            new RevocarConsentimientoLecturaCommand(vacio ? Guid.Empty : visto.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        nuevo.EstaRevocado.Should().BeFalse("C2 se concedió después de que se viera C1");
        _unitOfWork.VecesGuardado.Should().Be(0);

        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(nuevo.Id), CancellationToken.None))
            .EsExitoso.Should().BeTrue("con el consentimiento vigente identificado sí se revoca");
        nuevo.EstaRevocado.Should().BeTrue();
    }

    [Fact]
    public async Task Sin_autoridad_un_identificador_que_no_coincide_no_distingue_decision_cambiada_de_la_denegacion()
    {
        // La comparación con la fila vista va después de capacidad y autoridad: si no, una cuenta sin autoridad sabría si
        // hay consentimiento o revocación vigente y cuál es su id.
        var consentimiento = PrepararConsentimiento();
        var revocacion = PrepararRevocacionVigente(_tenantTce);
        var gestor = new UsuarioConPapel(Guid.NewGuid(), "GestorCae", PapelActivo.TenantDeOrigen);
        var puerta = new AutorizacionInboundQuePermite();

        (await RevocarGlobal(gestor, puerta).Handle(new RevocarConsentimientoLecturaCommand(Guid.NewGuid()), CancellationToken.None))
            .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo);
        (await Restablecer(gestor, puerta).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce, Guid.NewGuid()), CancellationToken.None))
            .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo);

        consentimiento.EstaRevocado.Should().BeFalse();
        revocacion.EstaVigente.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_revocacion_de_otro_Tenant_TCE_no_es_del_ambito_y_no_cierra_nada()
    {
        var deOtro = PrepararRevocacionVigente(_otroTce);
        var propia = PrepararRevocacionVigente(_tenantTce);

        (await Restablecer(Admin()).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce, deOtro.Id), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinRevocacion.Codigo);

        deOtro.EstaVigente.Should().BeTrue();
        propia.EstaVigente.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Por MediatR, con <see cref="ValidationBehavior{TRequest,TResponse}"/> y los validadores reales de Application: un
    /// identificador vacío no se rechaza antes del handler, porque eso respondería a quien no tiene autoridad del Tenant TEC
    /// algo distinto de la denegación. Con autoridad, el handler lo trata como decisión cambiada.
    /// </summary>
    [Fact]
    public async Task Por_MediatR_un_identificador_vacio_sin_autoridad_responde_la_denegacion_y_con_ella_decision_cambiada()
    {
        var consentimiento = PrepararConsentimiento();
        var revocacion = PrepararRevocacionVigente(_tenantTce);
        var gestor = new UsuarioConPapel(Guid.NewGuid(), "GestorCae", PapelActivo.TenantDeOrigen);
        var puerta = new AutorizacionInboundQuePermite();

        await using (var sinAutoridad = Mediador(RevocarGlobal(gestor, puerta), Restablecer(gestor, puerta)))
        {
            var mediador = sinAutoridad.GetRequiredService<IMediator>();
            (await mediador.Send(new RevocarConsentimientoLecturaCommand(Guid.Empty)))
                .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo);
            (await mediador.Send(new RestablecerLecturaTenantTceCommand(Guid.Empty, Guid.Empty)))
                .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo);
        }

        var admin = Admin();
        await using (var conAutoridad = Mediador(RevocarGlobal(admin), Restablecer(admin)))
        {
            var mediador = conAutoridad.GetRequiredService<IMediator>();
            (await mediador.Send(new RevocarConsentimientoLecturaCommand(Guid.Empty)))
                .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
            (await mediador.Send(new RestablecerLecturaTenantTceCommand(_tenantTce, Guid.Empty)))
                .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        }

        consentimiento.EstaRevocado.Should().BeFalse();
        revocacion.EstaVigente.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// MediatR con el <see cref="ValidationBehavior{TRequest,TResponse}"/> y todos los validadores de Application, como los
    /// registra <c>AddApplication</c>; los dos handlers, con sus dobles.
    /// </summary>
    private static ServiceProvider Mediador(
        RevocarConsentimientoLecturaCommandHandler revocar, RestablecerLecturaTenantTceCommandHandler restablecer)
    {
        var servicios = new ServiceCollection();
        servicios.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<ConsentimientoLecturaHandlersTests>());
        servicios.AddValidatorsFromAssemblyContaining<RevocarConsentimientoLecturaCommand>();
        servicios.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
        servicios.AddSingleton<IRequestHandler<RevocarConsentimientoLecturaCommand, Result>>(revocar);
        servicios.AddSingleton<IRequestHandler<RestablecerLecturaTenantTceCommand, Result>>(restablecer);
        return servicios.BuildServiceProvider();
    }

    /// <summary>Regla confirmada por Chris, 2026-12-02.</summary>
    [Fact]
    public async Task La_revocacion_de_un_Tenant_TCE_sobrevive_a_la_revocacion_global_y_a_un_consentimiento_nuevo()
    {
        var admin = Admin();
        (await Dar(admin).Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(_repositorio.Consentimientos.Single().Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await Dar(admin).Handle(Solicitud(), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.Revocaciones.Should().ContainSingle().Which.EstaVigente.Should().BeTrue();
    }

    // ── Panorama ──────────────────────────────────────────────────────────────────────

    private Task<bool> MenuAsync() =>
        new TieneContratoAccesoVinculadoQueryHandler(_lector, new AutorizacionInboundQuePermite(), new QueryContextFalso(_repositorio))
            .Handle(new TieneContratoAccesoVinculadoQuery(), default);

    [Fact]
    public async Task Sin_contratos_la_autorizacion_unica_se_puede_ver_y_revocar_y_solo_la_vigente_abre_el_menu()
    {
        _lector.Contratos.Clear();
        var admin = Admin();
        var vigente = PrepararConsentimiento();
        (await MenuAsync()).Should().BeTrue();
        var panorama = await Quien(admin, new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), default);
        panorama!.TenantsTce.Should().BeEmpty();
        panorama.Consentimiento!.ConsentimientoId.Should().Be(vigente.Id);
        (await RevocarGlobal(admin).Handle(new RevocarConsentimientoLecturaCommand(panorama.Consentimiento.ConsentimientoId), default))
            .EsExitoso.Should().BeTrue();
        (await MenuAsync()).Should().BeFalse();

        var revocacion = PrepararRevocacionVigente(_otroTce);
        (await MenuAsync()).Should().BeTrue("todavía se puede restablecer");
        revocacion.Restablecer(Guid.NewGuid(), DateTime.UtcNow);
        (await MenuAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_contrato_ni_consentimiento_basta_la_relacion_propia_que_permite_revocar(bool porConfirmacion)
    {
        if (porConfirmacion)
            _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        else
        {
            Asignar(_tenantTce, _lector.Contratos.Single(), NuevoTrabajador());
            _repositorio.Asignaciones.Single().Retirar(Guid.NewGuid(), DateTime.UtcNow);
        }
        _lector.Contratos.Clear();

        (await MenuAsync()).Should().BeTrue();
        var admin = Admin();
        var panorama = await Quien(admin, new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), default);
        var tce = panorama!.TenantsTce.Should().ContainSingle().Subject;
        tce.TenantTceId.Should().Be(_tenantTce);
        tce.Contratos.Should().BeEmpty();
        (await RevocarTce(admin).Handle(new RevocarLecturaTenantTceCommand(tce.TenantTceId), default))
            .EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task La_traza_del_indice_no_adelanta_la_ultima_lectura_de_una_persona()
    {
        var apertura = DateTime.UtcNow.AddMinutes(-1);
        Anotar(_tenantTce, Guid.NewGuid(), apertura);
        Anotar(_tenantTce, null, apertura.AddSeconds(1));
        typeof(AccesoLecturaInbound).GetProperty(nameof(AccesoLecturaInbound.Tipo))!
            .SetValue(_repositorio.Accesos.Last(), TipoAccesoLecturaInbound.IndicePendientes);
        Anotar(_tenantTce, null, apertura.AddSeconds(2));
        typeof(AccesoLecturaInbound).GetProperty(nameof(AccesoLecturaInbound.Tipo))!
            .SetValue(_repositorio.Accesos.Last(), TipoAccesoLecturaInbound.EntregasSinDecidir);

        var consulta = Quien(Admin(), new AutorizacionInboundQuePermite());
        var panorama = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        panorama!.TenantsTce.Single(t => t.TenantTceId == _tenantTce).UltimaLecturaUtc.Should().Be(apertura);
    }

    [Fact]
    public async Task Solo_entrega_conserva_la_lectura_por_contrato_sin_consultar_el_directorio_ni_contar_trabajadores()
    {
        var otorgante = Guid.NewGuid();
        _repositorio.Consentimientos.Add(ConsentimientoLecturaDocumental.Otorgar(otorgante, "v1", DateTime.UtcNow));
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, otorgante, DateTime.UtcNow));
        Asignar(_tenantTce, _lector.Contratos[0], NuevoTrabajador());
        var apertura = DateTime.UtcNow;
        Anotar(_tenantTce, Guid.NewGuid(), apertura);
        var directorio = new DirectorioFalso(new Dictionary<Guid, string>());
        var consulta = Quien(Admin(), new AutorizacionInboundQuePermite(), directorio);

        var entrega = await consulta.Handle(new ObtenerQuienLeeQuery(SoloEntrega: true), default);
        directorio.ConsultasNombres.Should().Be(0);
        entrega!.Registro.Should().BeNull();
        entrega.TieneCuentaPropiaAdministradora.Should().BeFalse();
        var destino = entrega.TenantsTce.Single(t => t.TenantTceId == _tenantTce);
        destino.TrabajadoresAsignados.Should().Be(0);
        destino.UltimaLecturaUtc.Should().BeNull();
        var completo = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        directorio.ConsultasNombres.Should().Be(1);
        var original = completo!.TenantsTce.Single(t => t.TenantTceId == _tenantTce);
        original.TrabajadoresAsignados.Should().Be(1);
        original.UltimaLecturaUtc.Should().Be(apertura);
        destino.Estado.Should().Be(original.Estado);
        destino.Contratos.Should().Equal(original.Contratos);
    }

    [Fact]
    public async Task Sin_consentimiento_solo_entrega_y_la_consulta_completa_devuelven_un_panorama_no_nulo()
    {
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        var consulta = Quien(Admin(), new AutorizacionInboundQuePermite());

        var completo = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        var entrega = await consulta.Handle(new ObtenerQuienLeeQuery(SoloEntrega: true), default);

        completo.Should().NotBeNull();
        completo!.Consentimiento.Should().BeNull();
        completo.TenantsTce.Single(t => t.TenantTceId == _tenantTce).Estado.Should().Be(EstadoLecturaTenantTce.SinConsentimiento);
        entrega.Should().NotBeNull();
        entrega!.Consentimiento.Should().Be(completo.Consentimiento);
    }

    [Fact]
    public async Task Solo_entrega_conserva_el_estado_de_la_consulta_completa_con_revocacion_vigente()
    {
        PrepararConsentimiento();
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        PrepararRevocacionVigente(_tenantTce);
        var consulta = Quien(Admin(), new AutorizacionInboundQuePermite());

        var completo = await consulta.Handle(new ObtenerQuienLeeQuery(), default);
        var entrega = await consulta.Handle(new ObtenerQuienLeeQuery(SoloEntrega: true), default);

        var original = completo!.TenantsTce.Single(t => t.TenantTceId == _tenantTce);
        original.Estado.Should().Be(EstadoLecturaTenantTce.RevocadaPorTi);
        entrega!.TenantsTce.Single(t => t.TenantTceId == _tenantTce).Estado.Should().Be(original.Estado);
    }

    [Fact]
    public async Task El_panorama_da_el_consentimiento_visto_y_cada_Tenant_TCE_con_su_revocacion_confirmacion_y_contratos()
    {
        var otorgante = Guid.NewGuid();
        var visto = ConsentimientoLecturaDocumental.Otorgar(otorgante, "v1", new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc));
        _repositorio.Consentimientos.Add(visto);
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, otorgante, DateTime.UtcNow));
        Asignar(_tenantTce, _lector.Contratos[0], NuevoTrabajador());
        var soloRevocado = PrepararRevocacionVigente(_otroTce);
        var directorio = new DirectorioFalso(new Dictionary<Guid, string> { [otorgante] = "Javier Lacasa" });

        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite(), directorio)
            .Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        panorama.Should().NotBeNull();
        panorama!.Consentimiento.Should().Be(new ConsentimientoVigenteDto(
            visto.Id, new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc), "v1", "Javier Lacasa"), "revocarlo exige el id del visto (E13)");
        var conContrato = panorama.TenantsTce.Single(t => t.TenantTceId == _tenantTce);
        conContrato.Nombre.Should().Be("Cliente S.A.");
        conContrato.RevocadaEnUtc.Should().BeNull();
        conContrato.Confirmacion.Should().Be(EstadoConfirmacionPar.Confirmado);
        conContrato.TrabajadoresAsignados.Should().Be(1);
        conContrato.Contratos.Should().ContainSingle().Which.CentroNombre.Should().Be("Planta");
        conContrato.Contratos[0].EnVigor.Should().BeTrue();
        conContrato.Estado.Should().Be(EstadoLecturaTenantTce.Lee);
        var revocado = panorama.TenantsTce.Single(t => t.TenantTceId == _otroTce);
        revocado.Nombre.Should().BeNull("sin contrato vinculado no hay razón social que decir, y no se inventa");
        revocado.RevocadaEnUtc.Should().Be(soloRevocado.RevocadaEnUtc);
        revocado.RevocacionId.Should().Be(soloRevocado.Id, "la pantalla restablece exactamente esta revocación (E03)");
        conContrato.RevocacionId.Should().BeNull();
        revocado.Confirmacion.Should().Be(EstadoConfirmacionPar.SinDecidir);
        revocado.Contratos.Should().BeEmpty();
        revocado.Estado.Should().Be(EstadoLecturaTenantTce.RevocadaPorTi);
    }

    // ── Estado de lectura efectivo (ronda 1: «Lee» solo cuando la base deja leer) ─────────

    public enum Caso { Lee, Revocada, SinConfirmar, Rechazado, ContratoPendiente, ContratoVencido, ContratoFuturo, SinConsentimiento }

    [Theory]
    [InlineData(Caso.Lee, EstadoLecturaTenantTce.Lee)]
    [InlineData(Caso.Revocada, EstadoLecturaTenantTce.RevocadaPorTi)]
    [InlineData(Caso.SinConfirmar, EstadoLecturaTenantTce.SinConfirmar)]
    [InlineData(Caso.Rechazado, EstadoLecturaTenantTce.Rechazado)]
    [InlineData(Caso.ContratoPendiente, EstadoLecturaTenantTce.SinContratoEnVigor)]
    [InlineData(Caso.ContratoVencido, EstadoLecturaTenantTce.SinContratoEnVigor)]
    [InlineData(Caso.ContratoFuturo, EstadoLecturaTenantTce.SinContratoEnVigor)]
    [InlineData(Caso.SinConsentimiento, EstadoLecturaTenantTce.SinConsentimiento)]
    public async Task El_estado_de_lectura_de_cada_Tenant_TCE_sigue_la_regla_de_la_base(Caso caso, EstadoLecturaTenantTce esperado)
    {
        var hoy = DiaDeNegocio.Hoy();
        _lector.Contratos.Clear();
        var contrato = caso switch
        {
            Caso.ContratoPendiente => Contrato(_tenantTce, "PendienteDeConfirmar", hoy.AddDays(-30), null),
            Caso.ContratoVencido => Contrato(_tenantTce, "Activo", hoy.AddDays(-60), hoy.AddDays(-1)),
            Caso.ContratoFuturo => Contrato(_tenantTce, "Activo", hoy.AddDays(1), null),
            _ => Contrato(_tenantTce, "Activo", hoy.AddDays(-30), hoy),
        };
        _lector.Contratos.Add(contrato);
        if (caso is Caso.ContratoPendiente or Caso.ContratoVencido or Caso.ContratoFuturo)
            _lector.ContratosSinLecturaActual.Add(contrato.ContratoAccesoId);
        if (caso != Caso.SinConsentimiento)
            PrepararConsentimiento();
        if (caso == Caso.Rechazado)
            _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Rechazar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        else if (caso != Caso.SinConfirmar)
            _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        if (caso == Caso.Revocada)
            PrepararRevocacionVigente(_tenantTce);

        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        var tce = panorama!.TenantsTce.Should().ContainSingle().Subject;
        tce.Estado.Should().Be(esperado);
        (tce.ConfirmadaEnUtc is not null).Should().Be(caso is not (Caso.SinConfirmar or Caso.Rechazado),
            "rechazar al Tenant TCE no es darle una confirmación");
        (tce.RevocadaEnUtc is not null).Should().Be(caso == Caso.Revocada, "la revocación se conserva aparte para poder restablecerla");
    }

    // El lector de la base aplica D10. La consulta traslada su resultado al estado de lectura y al recuento.
    [Theory]
    [InlineData("Finalizado", -1, true, EstadoLecturaTenantTce.SinContratoEnVigor)]
    [InlineData("Finalizado", -1, false, EstadoLecturaTenantTce.SinContratoEnVigor)]
    [InlineData("Finalizado", 0, true, EstadoLecturaTenantTce.Lee)]
    [InlineData("Finalizado", 3, false, EstadoLecturaTenantTce.Lee)]
    [InlineData("Activo", -1, false, EstadoLecturaTenantTce.SinContratoEnVigor)]
    public async Task Un_contrato_con_cierre_real_cuenta_segun_la_vigencia_que_devuelve_el_lector(
        string estado, int diasHastaElCierre, bool conFinFuturo, EstadoLecturaTenantTce esperado)
    {
        var hoy = DiaDeNegocio.Hoy();
        _lector.Contratos.Clear();
        var contrato = Contrato(_tenantTce, estado, hoy.AddDays(-10), conFinFuturo ? hoy.AddDays(10) : null, hoy.AddDays(diasHastaElCierre));
        _lector.Contratos.Add(contrato);
        if (diasHastaElCierre < 0)
            _lector.ContratosSinLecturaActual.Add(contrato.ContratoAccesoId);
        PrepararConsentimiento();
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        Asignar(_tenantTce, contrato, NuevoTrabajador());

        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        var tce = panorama!.TenantsTce.Single();
        tce.Estado.Should().Be(esperado);
        tce.Contratos.Single().EnVigor.Should().Be(esperado == EstadoLecturaTenantTce.Lee);
        tce.TrabajadoresAsignados.Should().Be(esperado == EstadoLecturaTenantTce.Lee ? 1 : 0, "un contrato cerrado no cuenta Trabajadores");
    }

    // Un Suspendido finalizado conserva la columna en Suspendido con el cierre real (ContratoAcceso.Finalizar, DECISION_LOG
    // 2026-12-06): el Tenant TEC lo ve Finalizado, no suspendido, y no le cuenta como en vigor ni el día del cierre.
    [Theory]
    [InlineData("Suspendido", 0, "Finalizado", false)]
    [InlineData("Suspendido", 5, "Finalizado", false)]
    [InlineData("Activo", 0, "Finalizado", true)]
    [InlineData("Finalizado", 0, "Finalizado", true)]
    [InlineData("Suspendido", null, "Suspendido", false)]
    [InlineData("Activo", null, "Activo", true)]
    public async Task El_Tenant_TEC_ve_Finalizado_el_contrato_con_cierre_real_aunque_la_columna_diga_Activo_o_Suspendido(
        string guardado, int? diasHastaElCierre, string mostrado, bool enVigor)
    {
        var hoy = DiaDeNegocio.Hoy();
        _lector.Contratos.Clear();
        var vinculado = Contrato(_tenantTce, guardado, hoy.AddDays(-10), null,
            diasHastaElCierre is { } dias ? hoy.AddDays(dias) : null);
        _lector.Contratos.Add(vinculado);
        if (guardado == "Suspendido")
            _lector.ContratosSinLecturaActual.Add(vinculado.ContratoAccesoId);
        PrepararConsentimiento();
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));

        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        var contrato = panorama!.TenantsTce.Single().Contratos.Single();
        contrato.Estado.Should().Be(mostrado);
        contrato.EnVigor.Should().Be(enVigor);
    }

    // La retirada puede confirmarse entre la lista de contratos y la consulta de vigencia para la lectura.
    [Fact]
    public async Task Una_retirada_entre_consultas_corta_la_lectura_y_al_recargar_desaparece_el_contrato()
    {
        var hoy = DiaDeNegocio.Hoy();
        _lector.Contratos.Clear();
        var sinParticipacion = Contrato(_tenantTce, "Activo", hoy.AddDays(-30), null);
        _lector.Contratos.Add(sinParticipacion);
        _lector.ContratosSinLecturaActual.Add(sinParticipacion.ContratoAccesoId);
        PrepararConsentimiento();
        var confirmadaEn = DateTime.UtcNow.AddDays(-3);
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), confirmadaEn));
        Asignar(_tenantTce, sinParticipacion, NuevoTrabajador());

        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        var tce = panorama!.TenantsTce.Single();
        tce.Estado.Should().Be(EstadoLecturaTenantTce.SinContratoEnVigor);
        tce.TrabajadoresAsignados.Should().Be(0);
        var contrato = tce.Contratos.Should().ContainSingle("la primera consulta precede a la retirada").Subject;
        contrato.EnVigor.Should().BeFalse();
        contrato.Estado.Should().Be("Activo");

        _lector.Contratos.Clear();
        var recarga = await Quien(Admin(), new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);
        var revocable = recarga!.TenantsTce.Should().ContainSingle().Subject;
        revocable.TenantTceId.Should().Be(_tenantTce);
        revocable.Nombre.Should().BeNull();
        revocable.ConfirmadaEnUtc.Should().Be(confirmadaEn);
        revocable.Contratos.Should().BeEmpty();
        revocable.TrabajadoresAsignados.Should().Be(0);
        revocable.Estado.Should().Be(EstadoLecturaTenantTce.SinContratoEnVigor);

        // Control: con la Participación vigente, el mismo contrato da lectura y cuenta su Trabajador.
        _lector.Contratos.Add(sinParticipacion);
        _lector.ContratosSinLecturaActual.Clear();
        var conParticipacion = (await Quien(Admin(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerQuienLeeQuery(), CancellationToken.None))!.TenantsTce.Single();
        conParticipacion.Estado.Should().Be(EstadoLecturaTenantTce.Lee);
        conParticipacion.TrabajadoresAsignados.Should().Be(1);
        conParticipacion.Contratos.Single().EnVigor.Should().BeTrue();
    }

    // Con dos contratos del mismo par, uno que sigue dando lectura basta para «Lee», y solo cuentan sus Trabajadores.
    [Fact]
    public async Task Con_dos_contratos_solo_cuentan_los_Trabajadores_del_que_tiene_Participacion_vigente()
    {
        var hoy = DiaDeNegocio.Hoy();
        _lector.Contratos.Clear();
        var conParticipacion = Contrato(_tenantTce, "Activo", hoy.AddDays(-30), null);
        var sinParticipacion = Contrato(_tenantTce, "Activo", hoy.AddDays(-20), null);
        _lector.Contratos.AddRange([conParticipacion, sinParticipacion]);
        _lector.ContratosSinLecturaActual.Add(sinParticipacion.ContratoAccesoId);
        PrepararConsentimiento();
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        Asignar(_tenantTce, conParticipacion, NuevoTrabajador());
        Asignar(_tenantTce, sinParticipacion, NuevoTrabajador());
        Asignar(_tenantTce, sinParticipacion, NuevoTrabajador());

        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        var tce = panorama!.TenantsTce.Single();
        tce.Estado.Should().Be(EstadoLecturaTenantTce.Lee);
        tce.TrabajadoresAsignados.Should().Be(1);
        tce.Contratos.Single(c => c.ContratoAccesoId == conParticipacion.ContratoAccesoId).EnVigor.Should().BeTrue();
        tce.Contratos.Single(c => c.ContratoAccesoId == sinParticipacion.ContratoAccesoId).EnVigor.Should().BeFalse();
    }

    [Fact]
    public async Task La_lectura_usa_la_vigencia_del_lector_si_el_contrato_se_reanudo_despues_de_listarlo()
    {
        _lector.Contratos.Clear();
        var contratoSuspendidoAlListar = Contrato(_tenantTce, "Suspendido", DiaDeNegocio.Hoy().AddDays(-30), null);
        _lector.Contratos.Add(contratoSuspendidoAlListar);
        PrepararConsentimiento();
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(_tenantTce, Guid.NewGuid(), DateTime.UtcNow));
        Asignar(_tenantTce, contratoSuspendidoAlListar, NuevoTrabajador());

        // El contrato se reanudó entre las dos lecturas. El lector devuelve su id al consultar la vigencia actual.
        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        var tce = panorama!.TenantsTce.Single();
        tce.Estado.Should().Be(EstadoLecturaTenantTce.Lee);
        tce.TrabajadoresAsignados.Should().Be(1);
        tce.Contratos.Should().ContainSingle().Which.EnVigor.Should().BeTrue();
    }

    [Fact]
    public async Task Solo_cuentan_los_Trabajadores_legibles_asignados_a_un_contrato_en_vigor_y_a_su_mismo_Centro()
    {
        var hoy = DiaDeNegocio.Hoy();
        _lector.Contratos.Clear();
        var enVigor = Contrato(_tenantTce, "Activo", hoy.AddDays(-30), null);
        var vencido = Contrato(_tenantTce, "Activo", hoy.AddDays(-60), hoy.AddDays(-1));
        _lector.Contratos.AddRange([enVigor, vencido]);
        _lector.ContratosSinLecturaActual.Add(vencido.ContratoAccesoId);

        var cuenta = NuevoTrabajador();
        Asignar(_tenantTce, enVigor, cuenta);
        Asignar(_tenantTce, enVigor, cuenta, centroId: Guid.NewGuid()); // el mismo Trabajador en otro Centro: sigue siendo uno
        Asignar(_tenantTce, enVigor with { ContratoAccesoId = Guid.NewGuid() }, NuevoTrabajador()); // contrato no vinculado
        Asignar(_tenantTce, enVigor with { CentroId = Guid.NewGuid() }, NuevoTrabajador()); // Centro que no es el del contrato
        Asignar(_tenantTce, vencido, NuevoTrabajador()); // contrato fuera de vigor
        Asignar(_tenantTce, enVigor, NuevoTrabajador(), estado: EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar); // sin confirmar por el Tenant TCE
        Asignar(_tenantTce, enVigor, NuevoTrabajador(), estado: EstadoAsignacionTrabajadorContrato.Rechazada); // rechazada por el Tenant TCE
        var anonimizado = NuevoTrabajador();
        anonimizado.Anonimizar(DateTime.UtcNow);
        Asignar(_tenantTce, enVigor, anonimizado);
        var eliminado = NuevoTrabajador();
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        Asignar(_tenantTce, enVigor, eliminado);
        Asignar(_tenantTce, enVigor, Trabajador.DeEmpresa(Guid.NewGuid(), "Sin", "Fila", "60005399D")); // no está en el Tenant
        var retirada = AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantTce, enVigor.ContratoAccesoId, enVigor.CentroId, NuevoTrabajador().Id, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        retirada.Retirar(Guid.NewGuid(), DateTime.UtcNow);
        _repositorio.Asignaciones.Add(retirada);

        var panorama = await Quien(Admin(), new AutorizacionInboundQuePermite()).Handle(new ObtenerQuienLeeQuery(), CancellationToken.None);

        panorama!.TenantsTce.Single().TrabajadoresAsignados.Should().Be(1);
    }

    // ── Carreras (dos peticiones a la vez) ──────────────────────────────────────────────

    /// <summary>Las altas: la segunda choca con el índice único filtrado.</summary>
    public static TheoryData<string, string> CarrerasDeAlta => new()
    {
        { "Dar", ConsentimientoLecturaErrores.YaDado.Codigo },
        { "RevocarTce", ConsentimientoLecturaErrores.LecturaYaRevocada.Codigo },
    };

    /// <summary>Los cierres: la fila vista la cerró otra petición entre la lectura y el guardado (E03, E13).</summary>
    public static TheoryData<string> CarrerasDeCierre => new() { "RevocarGlobal", "Restablecer" };

    [Theory]
    [MemberData(nameof(CarrerasDeAlta))]
    public async Task La_carrera_que_pierde_contra_el_indice_unico_descarta_y_responde_el_error_de_negocio(string handler, string codigo)
    {
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("carrera", new ExcepcionPostgresFalsa("23505"));

        var resultado = await Ejecutar(handler, Admin());

        resultado.Error.Codigo.Should().Be(codigo);
        _descarte.VecesDescartado.Should().Be(1, "lo que el guardado fallido dejó rastreado no puede guardarlo el siguiente Command");
    }

    [Theory]
    [MemberData(nameof(CarrerasDeAlta))]
    public async Task La_carrera_de_alta_que_pierde_contra_el_token_de_concurrencia_tambien(string handler, string codigo)
    {
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateConcurrencyException("carrera");

        (await Ejecutar(handler, Admin())).Error.Codigo.Should().Be(codigo);
        _descarte.VecesDescartado.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(CarrerasDeCierre))]
    public async Task El_cierre_que_pierde_contra_el_disparador_de_fila_cerrada_responde_decision_cambiada(string handler)
    {
        PrepararCierre(handler);
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("carrera", new ExcepcionPostgresFalsa("23514"));

        (await Ejecutar(handler, Admin())).Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        _descarte.VecesDescartado.Should().Be(1, "lo que el guardado fallido dejó rastreado no puede guardarlo el siguiente Command");
    }

    [Theory]
    [MemberData(nameof(CarrerasDeCierre))]
    public async Task El_cierre_cuyo_UPDATE_no_encuentra_la_fila_tambien_responde_decision_cambiada(string handler)
    {
        PrepararCierre(handler);
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateConcurrencyException("carrera");

        (await Ejecutar(handler, Admin())).Error.Codigo.Should().Be(ConsentimientoLecturaErrores.DecisionCambiada.Codigo);
        _descarte.VecesDescartado.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(CarrerasDeCierre))]
    public async Task Un_cierre_no_traduce_una_violacion_de_unicidad_que_no_puede_ser_su_carrera(string handler)
    {
        // Cerrar una fila solo saca filas del índice único filtrado: un 23505 aquí sería otra cosa y no se disfraza.
        PrepararCierre(handler);
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("otra cosa", new ExcepcionPostgresFalsa("23505"));

        await FluentActions.Awaiting(() => Ejecutar(handler, Admin())).Should().ThrowAsync<DbUpdateException>();
        _descarte.VecesDescartado.Should().Be(0);
    }

    private void PrepararCierre(string handler)
    {
        if (handler == "RevocarGlobal")
            PrepararConsentimiento();
        else
            PrepararRevocacionVigente(_tenantTce);
    }

    [Fact]
    public async Task Un_fallo_de_guardado_que_no_es_carrera_no_se_disfraza_de_error_de_negocio()
    {
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("otra cosa", new ExcepcionPostgresFalsa("23503"));

        await FluentActions.Awaiting(() => Ejecutar("Dar", Admin())).Should().ThrowAsync<DbUpdateException>();
        _descarte.VecesDescartado.Should().Be(0);
    }

    // ── Revocar a un Tenant TCE que la lista ya no nombra ──────────────────────────────

    [Fact]
    public async Task Se_puede_revocar_a_un_Tenant_TCE_sin_linea_vigente_si_hay_confirmacion_del_par()
    {
        var sinLinea = Guid.NewGuid();
        _repositorio.Confirmaciones.Add(ConfirmacionTenantTce.Confirmar(sinLinea, Guid.NewGuid(), DateTime.UtcNow));

        (await RevocarTce(Admin()).Handle(new RevocarLecturaTenantTceCommand(sinLinea), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _repositorio.Revocaciones.Should().ContainSingle().Which.TenantTceId.Should().Be(sinLinea);
    }

    [Fact]
    public async Task Se_puede_revocar_a_un_Tenant_TCE_sin_linea_vigente_si_hay_una_asignacion_aunque_este_retirada()
    {
        var sinLinea = Guid.NewGuid();
        var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
            sinLinea, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        asignacion.Retirar(Guid.NewGuid(), DateTime.UtcNow);
        _repositorio.Asignaciones.Add(asignacion);

        (await RevocarTce(Admin()).Handle(new RevocarLecturaTenantTceCommand(sinLinea), CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task No_se_revoca_al_propio_Tenant_ni_sin_Tenant_resuelto()
    {
        (await RevocarTce(Admin()).Handle(new RevocarLecturaTenantTceCommand(_tenantPropio), CancellationToken.None))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinContratoVinculado.Codigo);

        // Sin Tenant resuelto no hay cuenta del propio Tenant que comprobar: falla cerrado en la autoridad (B9-2).
        (await RevocarTce(Admin(), sinTenant: true).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None))
            .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministradorConCuentaPropia.Codigo);

        _repositorio.Revocaciones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
        _lector.Llamadas.Should().Be(0, "el propio Tenant se rechaza antes de leer nada");
    }

    // ── Andamiaje ─────────────────────────────────────────────────────────────────────

    private static readonly DisponibilidadAutorizacionUnica Habilitada = new("Development", () => "true", () => null);
    private static readonly EmpresaAutorizanteTec EmpresaPropia = new("Empresa propia", "B10380186", Guid.NewGuid());
    private static DarConsentimientoLecturaCommand Solicitud() => new(TextoAutorizacionUnica.Vigente.Version, EmpresaPropia);

    private DarConsentimientoLecturaCommandHandler Dar(ICurrentUserService usuario, IAutorizacionInbound? puerta = null) =>
        CrearConcesion(usuario, Habilitada, puerta);

    private DarConsentimientoLecturaCommandHandler CrearConcesion(
        ICurrentUserService usuario, DisponibilidadAutorizacionUnica? publicacion, IAutorizacionInbound? puerta = null,
        IActorAuditoria? actor = null, ISesionPrivilegiadaActual? sesion = null) =>
        new(_repositorio, usuario, TimeProvider.System, _unitOfWork, puerta ?? new AutorizacionInbound(usuario),
            sesion ?? new SesionFija(null), actor ?? new ActorDelUsuario(usuario), _descarte,
            new TenantActualFalso(_tenantPropio), _cuentas, new QueryContextFalso(_repositorio), _transaccion, TenantsConBase(), publicacion);

    private RevocarConsentimientoLecturaCommandHandler RevocarGlobal(ICurrentUserService usuario, IAutorizacionInbound? puerta = null) =>
        new(_repositorio, usuario, TimeProvider.System, _unitOfWork, puerta ?? new AutorizacionInbound(usuario), _descarte,
            new TenantActualFalso(_tenantPropio), _cuentas);

    private RevocarLecturaTenantTceCommandHandler RevocarTce(
        ICurrentUserService usuario, IAutorizacionInbound? puerta = null, bool sinTenant = false) =>
        new(_repositorio, _lector, usuario, TimeProvider.System, _unitOfWork, puerta ?? new AutorizacionInbound(usuario),
            new TenantActualFalso(sinTenant ? null : _tenantPropio), _descarte, _cuentas);

    private RestablecerLecturaTenantTceCommandHandler Restablecer(ICurrentUserService usuario, IAutorizacionInbound? puerta = null) =>
        new(_repositorio, usuario, TimeProvider.System, _unitOfWork, puerta ?? new AutorizacionInbound(usuario), _descarte,
            new TenantActualFalso(_tenantPropio), _cuentas);

    private ObtenerQuienLeeQueryHandler Quien(ICurrentUserService usuario, IAutorizacionInbound puerta, IDirectorioUsuariosService? directorio = null,
        DisponibilidadAutorizacionUnica? publicacion = null) =>
        new(new QueryContextFalso(_repositorio), _lector, new TrabajadoresFalsos(_trabajadores),
            directorio ?? new DirectorioFalso(new Dictionary<Guid, string>()), usuario, puerta, new TenantActualFalso(_tenantPropio), _cuentas, publicacion);

    private Task<Result> Ejecutar(string handler, ICurrentUserService usuario) => handler switch
    {
        "Dar" => Dar(usuario).Handle(Solicitud(), CancellationToken.None),
        "RevocarGlobal" => RevocarGlobal(usuario).Handle(new RevocarConsentimientoLecturaCommand(_repositorio.Consentimientos.Single().Id), CancellationToken.None),
        "RevocarTce" => RevocarTce(usuario).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None),
        "Restablecer" => Restablecer(usuario).Handle(new RestablecerLecturaTenantTceCommand(_tenantTce, _repositorio.Revocaciones.Single().Id), CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(handler), handler, null),
    };

    private static ContratoVinculadoTecDto Contrato(Guid tenantTce, string estado, DateOnly inicio, DateOnly? fin, DateOnly? cierre = null) =>
        new(Guid.NewGuid(), tenantTce, "Cliente S.A.", Guid.NewGuid(), "Planta", estado, inicio, fin, cierre);

    private Trabajador NuevoTrabajador()
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Alba", "60005301A");
        _trabajadores.Add(trabajador);
        return trabajador;
    }

    // Por defecto Confirmada, la que da lectura (C4). La transición la escribe el Tenant TCE en la base, no el dominio, así
    // que aquí se fija por reflexión.
    private void Asignar(Guid tenantTce, ContratoVinculadoTecDto contrato, Trabajador trabajador, Guid? centroId = null,
        EstadoAsignacionTrabajadorContrato estado = EstadoAsignacionTrabajadorContrato.Confirmada)
    {
        var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
            tenantTce, contrato.ContratoAccesoId, centroId ?? contrato.CentroId, trabajador.Id, Guid.NewGuid(), DateTime.UtcNow);
        typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.Estado))!
            .SetValue(asignacion, estado);
        _repositorio.Asignaciones.Add(asignacion);
    }

    private async Task<List<Result>> EjecutarTodosAsync(ICurrentUserService usuario, IAutorizacionInbound puerta) =>
    [
        await Dar(usuario, puerta).Handle(Solicitud(), CancellationToken.None),
        // Con los identificadores de las filas vigentes: lo único que debe parar la escritura es la autoridad.
        await RevocarGlobal(usuario, puerta).Handle(
            new RevocarConsentimientoLecturaCommand(_repositorio.Consentimientos.Single(c => !c.EstaRevocado).Id), CancellationToken.None),
        await RevocarTce(usuario, puerta).Handle(new RevocarLecturaTenantTceCommand(_tenantTce), CancellationToken.None),
        await Restablecer(usuario, puerta).Handle(
            new RestablecerLecturaTenantTceCommand(_otroTce, _repositorio.Revocaciones.Single(r => r.TenantTceId == _otroTce).Id),
            CancellationToken.None),
    ];

    private ConsentimientoLecturaDocumental PrepararConsentimiento()
    {
        var consentimiento = ConsentimientoLecturaDocumental.Otorgar(Guid.NewGuid(), "v1", DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Consentimientos.Add(consentimiento);
        return consentimiento;
    }

    private RevocacionLecturaTenantTce PrepararRevocacionVigente(Guid tenantTce)
    {
        var revocacion = RevocacionLecturaTenantTce.Revocar(tenantTce, Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-5));
        _repositorio.Revocaciones.Add(revocacion);
        return revocacion;
    }

    private void AssertSinCambios(ConsentimientoLecturaDocumental consentimiento)
    {
        _repositorio.Consentimientos.Should().ContainSingle().Which.Should().BeSameAs(consentimiento);
        consentimiento.EstaRevocado.Should().BeFalse();
        _repositorio.Revocaciones.Should().ContainSingle().Which.EstaVigente.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Como el real, solo ve el Tenant actual: las filas de otro Tenant no están en la lista (en la base las oculta RLS).
    /// </summary>
    private sealed class RepositorioFalso : IConsentimientoLecturaRepository
    {
        public List<AccesoLecturaInbound> Accesos { get; } = [];
        public List<EmpresaAutorizanteTec> Propias { get; } = [EmpresaPropia];
        public Action? AlLeerPropias { get; set; }

        public List<ConsentimientoLecturaDocumental> Consentimientos { get; } = [];
        public List<RevocacionLecturaTenantTce> Revocaciones { get; } = [];
        public List<ConfirmacionTenantTce> Confirmaciones { get; } = [];
        public List<AsignacionTrabajadorContratoAcceso> Asignaciones { get; } = [];

        public Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoSinRevocarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Consentimientos.FirstOrDefault(c => !c.EstaRevocado));

        public Task<ConsentimientoLecturaDocumental?> ObtenerConsentimientoAsync(Guid consentimientoId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Consentimientos.FirstOrDefault(c => c.Id == consentimientoId));

        public void AgregarConsentimiento(ConsentimientoLecturaDocumental consentimiento) => Consentimientos.Add(consentimiento);

        public List<ContinuacionSinAutorizacion> Continuaciones { get; } = [];

        /// <summary>Lo que otra petición confirma mientras esta espera: se ejecuta al conseguir el candado.</summary>
        public Action? AlTomarCandado { get; set; }
        public List<Guid> Candados { get; } = [];

        public Task TomarCandadoDeDecisionAsync(Guid tenantId, CancellationToken cancellationToken = default)
        {
            Candados.Add(tenantId);
            AlTomarCandado?.Invoke();
            return Task.CompletedTask;
        }

        public Task<bool> HuboConsentimientoDeVersionAsync(string versionTexto, CancellationToken cancellationToken = default) =>
            Task.FromResult(Consentimientos.Any(c => c.VersionTexto == versionTexto));

        public Task<bool> ContinuoSinAutorizarAsync(string versionTexto, CancellationToken cancellationToken = default) =>
            Task.FromResult(Continuaciones.Any(c => c.VersionTexto == versionTexto));

        public void AgregarContinuacion(ContinuacionSinAutorizacion continuacion) => Continuaciones.Add(continuacion);

        public Task<RevocacionLecturaTenantTce?> ObtenerRevocacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Revocaciones.FirstOrDefault(r => r.TenantTceId == tenantTceId && r.EstaVigente));

        public Task<RevocacionLecturaTenantTce?> ObtenerRevocacionAsync(Guid revocacionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Revocaciones.FirstOrDefault(r => r.Id == revocacionId));

        public void AgregarRevocacion(RevocacionLecturaTenantTce revocacion) => Revocaciones.Add(revocacion);

        public Task<bool> TieneRelacionPropiaConTenantTceAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Confirmaciones.Any(c => c.TenantTceId == tenantTceId) || Asignaciones.Any(a => a.TenantTceId == tenantTceId));
    }

    /// <summary>Solo los Trabajadores del Tenant actual; los eliminados también, para que el handler tenga que filtrarlos.</summary>
    private sealed class TrabajadoresFalsos(List<Trabajador> trabajadores) : ITrabajadoresQueryContext
    {
        public IQueryable<Trabajador> Trabajadores => new TestAsyncQueryable<Trabajador>(trabajadores.AsQueryable());

        public IQueryable<DeteccionTrabajador> DeteccionesTrabajador =>
            new TestAsyncQueryable<DeteccionTrabajador>(new List<DeteccionTrabajador>().AsQueryable());
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    /// <summary>Lo que Npgsql pone en <see cref="DbUpdateException.InnerException"/>: solo importa el SQLSTATE.</summary>
    private sealed class ExcepcionPostgresFalsa(string sqlState) : DbException("violación simulada")
    {
        public override string SqlState => sqlState;
    }

    private sealed class QueryContextFalso(RepositorioFalso repositorio) : IConsentimientoLecturaQueryContext
    {
        public IQueryable<EmpresaAutorizanteTec> EmpresasAutorizantes
        {
            get
            {
                repositorio.AlLeerPropias?.Invoke();
                return new TestAsyncQueryable<EmpresaAutorizanteTec>(repositorio.Propias.AsQueryable());
            }
        }

        public IQueryable<ConsentimientoLecturaDocumental> ConsentimientosLecturaDocumental =>
            new TestAsyncQueryable<ConsentimientoLecturaDocumental>(repositorio.Consentimientos.AsQueryable());

        public IQueryable<ContinuacionSinAutorizacion> ContinuacionesSinAutorizacion =>
            new TestAsyncQueryable<ContinuacionSinAutorizacion>(repositorio.Continuaciones.AsQueryable());

        public IQueryable<RevocacionLecturaTenantTce> RevocacionesLecturaTenantTce =>
            new TestAsyncQueryable<RevocacionLecturaTenantTce>(repositorio.Revocaciones.AsQueryable());

        public IQueryable<ConfirmacionTenantTce> ConfirmacionesTenantTce =>
            new TestAsyncQueryable<ConfirmacionTenantTce>(repositorio.Confirmaciones.AsQueryable());

        public IQueryable<AsignacionTrabajadorContratoAcceso> AsignacionesTrabajadorContratoAcceso =>
            new TestAsyncQueryable<AsignacionTrabajadorContratoAcceso>(repositorio.Asignaciones.AsQueryable());

        public IQueryable<DocumentoDelRegistroTec> DocumentosDelRegistro =>
            new TestAsyncQueryable<DocumentoDelRegistroTec>(Array.Empty<DocumentoDelRegistroTec>().AsQueryable());

        public IQueryable<AccesoLecturaInbound> AccesosLecturaInbound =>
            new TestAsyncQueryable<AccesoLecturaInbound>(repositorio.Accesos.AsQueryable());
    }

    private sealed class LectorFalso : ILectorContratosVinculadosTec
    {
        public List<ContratoVinculadoTecDto> Contratos { get; } = [];

        /// <summary>Cuántas veces se pidió la lista: quien no puede ver ni revocar no debe llegar a pedirla.</summary>
        public int Llamadas { get; private set; }

        public Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default)
        {
            Llamadas++;
            return Task.FromResult<IReadOnlyList<ContratoVinculadoTecDto>>(Contratos);
        }

        /// <summary>Resultado negativo del lector por el contrato o por su Participación. Los demás contratos cuentan hoy.</summary>
        public HashSet<Guid> ContratosSinLecturaActual { get; } = [];

        public int LlamadasParticipacion { get; private set; }

        public Task<IReadOnlyList<LimiteTrabajadoresSuperado>> LimitesSuperadosAsync(
            Guid contratoAccesoId, IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Aquí no se asigna.");

        public Task<bool> ContratoAdmiteAsignacionesAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Aquí no se asigna.");

        public Task<PlazasDelContratoTec> PlazasDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Aquí no se restaura.");

        public Task<IReadOnlySet<Guid>> ContratosConParticipacionVigenteAsync(CancellationToken cancellationToken = default)
        {
            LlamadasParticipacion++;
            return Task.FromResult<IReadOnlySet<Guid>>(
                Contratos.Select(c => c.ContratoAccesoId).Where(id => !ContratosSinLecturaActual.Contains(id)).ToHashSet());
        }
    }

    /// <summary><see cref="CurrentUserServiceFalso"/> con el papel activo que decide la capacidad ParticipanteTec.</summary>
    private sealed class UsuarioConPapel(Guid? usuarioId, string? rol, PapelActivo papel, Guid? tenantOrigenId = null)
        : CurrentUserServiceFalso(usuarioId, rol, tenantOrigenId), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class DirectorioFalso(IReadOnlyDictionary<Guid, string> nombres) : IDirectorioUsuariosService
    {
        public int ConsultasNombres { get; private set; }
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid id, CancellationToken ct = default) => Task.FromResult<Guid?>(null);
        public Task<bool> EsVisibleEnTenantActualAsync(Guid id, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
        {
            ConsultasNombres++;
            return Task.FromResult<IReadOnlyDictionary<Guid, string>>(nombres.Where(n => ids.Contains(n.Key)).ToDictionary());
        }
        public Task<bool> EsCuentaActivaConRolAsync(Guid id, Guid tenant, string rol, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(Guid tenant, string rol, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);
    }
}
