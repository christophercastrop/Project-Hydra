using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Lectura entre Tenants de Inbound bajo <c>cae_app_runtime</c> con contexto firmado, por
/// <see cref="LectorDocumentosInboundEnBase"/> y las funciones <c>app_inbound_*</c>, con el modelo del consentimiento único
/// (B-09a2): X es el Tenant TCE (lector, dueño de los contratos de acceso); Y, el Tenant TEC (Tenant propietario de los
/// Documentos, del consentimiento, de la confirmación del par y de las asignaciones de Trabajadores); W, otro Tenant TCE;
/// Z, otro Tenant TCE que vincula por su cuenta un contrato suyo con Y. Lo que prueba la base: sin la línea Inbound vigente
/// en el Producto Contratado de X (DN-7) no hay lectura; solo el contrato aceptado con el consentimiento y la confirmación
/// de Y, sin revocación para X, da lectura, y solo del alcance (Empresa propia elegida por Y y Trabajadores asignados a ese
/// contrato y Centro; sin sustituidos, anonimizados ni eliminados; nunca un tipo de categoría especial de salud); una
/// autorización M1 ya no decide nada; el Tenant lector y el usuario salen del token, no de la GUC; cada lectura deja su
/// fila en Y, amparada por el consentimiento, con el Tenant de origen del usuario, y el runtime no la escribe; el lector no
/// llama dentro de una transacción; y la vigencia del contrato en SQL es la de <see cref="ContratoAcceso.VigenteEn"/>.
/// </summary>
public partial class LecturaInboundBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _lector = new("Tenant del Cliente empresarial");
    private readonly Tenant _contratista = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroLector = new("Tenant de otro Cliente empresarial");
    // Los tres tipos del Tenant TEC se piden: así el reconocimiento médico solo queda fuera por ser de salud.
    private static readonly PedidosDelCentroDePrueba.Tipo[] _pedidos =
    [
        PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.Seguro,
        new("Reconocimiento médico", AmbitoAplicacion.Trabajador, SensibilidadDocumental.CategoriaEspecialSalud),
    ];
    private readonly Guid _tercero = Guid.NewGuid();
    private readonly Guid _usuarioLector = Guid.NewGuid();
    private readonly Guid _usuarioContratista = Guid.NewGuid();
    private readonly Guid _usuarioOtroLector = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    // Contratos de X. _bordes lleva cada contrato que tiene autorización vigente en Y, para comparar con VigenteEn.
    private readonly List<ContratoAcceso> _bordes = [];
    private ContratoAcceso _vigente = null!;
    private ContratoAcceso _sinVinculo = null!;
    private ContratoAcceso _sinAutorizacion = null!;
    private ContratoAcceso _revocada = null!;
    private ContratoAcceso _caducada = null!;
    private ContratoAcceso _otroDestinatario = null!;
    private ContratoAcceso _cerrado = null!;
    private ContratoAcceso _eliminado = null!;
    private ContratoAcceso _sinEmpresa = null!;
    private ContratoAcceso _autHastaHoy = null!;
    private ContratoAcceso _autDesdeHoy = null!;
    private ContratoAcceso _autDesdeManana = null!;

    // Contrato de Z vinculado por su cuenta con Y, sin que Y autorice nada a Z.
    private ContratoAcceso _deOtroLector = null!;

    // Las autorizaciones de los bordes de vigencia, para comparar con AutorizacionLecturaDocumental.VigenteEn.
    private readonly List<(ContratoAcceso Contrato, AutorizacionLecturaDocumental Autorizacion)> _vigenciasAutorizacion = [];

    // Producto Contratado de la línea Inbound de X (DN-7) y el Pagador TALVEG que lo paga.
    private const string PagadorDelLector = "cus_PagadorDelLector";
    private Guid _lineaInbound;

    // Lo que da lectura en Y desde B-09a2 (consentimiento y confirmación de X) y los Trabajadores de Y.
    private Guid _consentimiento;
    private Guid _confirmacion;
    private Guid _ana;
    private Guid _eva;
    private Guid _iker;

    // La autorización M1 de _vigente, que ya no da lectura.
    private Guid _autorizacionM1;

    // Documentos de Y.
    private Guid _sustituido;
    private Guid _anonimizadoDoc;
    private Guid _deTrabajadorAnonimizado;
    private Guid _deEmpresaPropiaEliminada;
    private Guid _deEmpresa;
    private Guid _deTrabajador;
    private Guid _deTrabajadorFuera;
    private Guid _deTrabajadorEliminado;
    private Guid _salud;
    private Guid _eliminadoDoc;
    private Guid _deContraparte;
    private Guid _empresaPropia;
    private Guid _empresaPropiaEliminada;
    private Guid _tipoDeEmpresa;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_lector.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_lector, _contratista, _otroLector);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioLector, _lector.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioContratista, _contratista.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioOtroLector, _otroLector.Id, roles[Roles.Administrador]);

            var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
            var contratistaLocal = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(cliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del Cliente empresarial");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            ContratoAcceso Contrato(DateOnly inicio, DateOnly? fin = null, bool vincular = true, bool pendiente = false)
            {
                var c = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, inicio, fin, null, pendienteDeConfirmar: pendiente);
                if (vincular) c.VincularTenantContratista(_contratista.Id);
                contexto.ContratosAcceso.Add(c);
                return c;
            }

            _vigente = Contrato(_hoy.AddDays(-10));
            _sinVinculo = Contrato(_hoy.AddDays(-10), vincular: false);
            _sinAutorizacion = Contrato(_hoy.AddDays(-10));
            _revocada = Contrato(_hoy.AddDays(-10));
            _caducada = Contrato(_hoy.AddDays(-10));
            _otroDestinatario = Contrato(_hoy.AddDays(-10));
            _cerrado = Contrato(_hoy.AddDays(-10));
            _cerrado.Finalizar(_hoy.AddDays(-1));
            _eliminado = Contrato(_hoy.AddDays(-10));
            _eliminado.MarcarComoEliminado(_usuarioLector);
            var cierreHoy = Contrato(_hoy.AddDays(-10));
            cierreHoy.Finalizar(_hoy);
            var cierreManana = Contrato(_hoy.AddDays(-10));
            cierreManana.Finalizar(_hoy.AddDays(1));
            // B-05: en fechas, los dos darían acceso; el estado lo quita (X-1 para el pendiente, B-18 para el suspendido).
            var suspendido = Contrato(_hoy.AddDays(-10));
            suspendido.Suspender();
            var pendiente = Contrato(_hoy.AddDays(-10), pendiente: true);
            // Se conservan los bordes exactos de inicio, fin y cierre incluso si la lectura empieza al día siguiente.
            _bordes.AddRange([
                _vigente, _cerrado, _eliminado, Contrato(_hoy.AddDays(1)), cierreHoy, suspendido, pendiente,
                cierreManana, Contrato(_hoy.AddDays(2)), Contrato(_hoy.AddDays(-10), _hoy.AddDays(1)),
                Contrato(_hoy), Contrato(_hoy.AddDays(-10), _hoy), Contrato(_hoy.AddDays(-10), _hoy.AddDays(-1))]);
            _sinEmpresa = Contrato(_hoy.AddDays(-10));
            _autHastaHoy = Contrato(_hoy.AddDays(-10));
            _autDesdeHoy = Contrato(_hoy.AddDays(-10));
            _autDesdeManana = Contrato(_hoy.AddDays(-10));

            // DN-7: sin la línea Inbound vigente en X, ninguna función app_inbound_* le responde.
            var lineaInbound = LineaInboundVigente();
            contexto.ProductosContratados.Add(lineaInbound);
            _lineaInbound = lineaInbound.Id;
            await contexto.SaveChangesAsync();
            await PedidosDelCentroDePrueba.PedirAsync(contexto, centro.Id, _pedidos);
        }

        await using (var contexto = Contexto(_otroLector.Id))
        {
            var cliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380210", false, null, null);
            var contratistaLocal = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(cliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del otro Cliente empresarial");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            _deOtroLector = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            _deOtroLector.VincularTenantContratista(_contratista.Id);
            contexto.ContratosAcceso.Add(_deOtroLector);
            // Z también tiene la línea Inbound: si no lee, es por el apretón, no por el gate DN-7.
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            await PedidosDelCentroDePrueba.PedirAsync(contexto, centro.Id, _pedidos);
        }

        await using (var contexto = Contexto(_contratista.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            var contraparte = Empresa.CrearComoCliente("Empresa contraparte de la contratista", "B10380202", false, null, null);
            var propiaEliminada = new Empresa("Empresa contratista anterior", "B10380228");
            contexto.Empresas.AddRange(propia, contraparte, propiaEliminada);
            // Y también tiene la línea Inbound: con el token de Y no lee el contrato de X por el apretón, no por el gate.
            contexto.ProductosContratados.Add(LineaInboundVigente());
            var general = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
            var deEmpresa = new TipoDocumento("Seguro de responsabilidad civil", null, false, 2, AmbitoAplicacion.Empresa, sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            var salud = new TipoDocumento("Reconocimiento médico", null, false, 3, AmbitoAplicacion.Trabajador);
            contexto.TiposDocumento.AddRange(general, deEmpresa, salud);
            await contexto.SaveChangesAsync();

            var asignado = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z");
            var fuera = Trabajador.DeEmpresa(propia.Id, "Luis", "García", "00000000T");
            var eliminado = Trabajador.DeEmpresa(propia.Id, "Eva", "Ruiz", "00000001R");
            var anonimizado = Trabajador.DeEmpresa(propia.Id, "Iker", "Sanz", "00000002W");
            contexto.Trabajadores.AddRange(asignado, fuera, eliminado, anonimizado);
            await contexto.SaveChangesAsync();

            var documentos = new[]
            {
                Documento.DeEmpresa(propia.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "y/empresa.pdf"),
                Documento.DeTrabajador(asignado.Id, general.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddYears(1)), "y/ana.pdf"),
                Documento.DeTrabajador(fuera.Id, general.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "y/luis.pdf"),
                Documento.DeTrabajador(eliminado.Id, general.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "y/eva.pdf"),
                Documento.DeTrabajador(asignado.Id, salud.Id, _hoy.AddMonths(-3), VigenciaDocumento.NoCaduca, "y/ana-salud.pdf"),
                Documento.DeTrabajador(asignado.Id, general.Id, _hoy.AddMonths(-4), VigenciaDocumento.NoCaduca, "y/ana-borrado.pdf"),
                Documento.DeEmpresa(contraparte.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "y/contraparte.pdf"),
                Documento.DeTrabajador(asignado.Id, general.Id, _hoy.AddMonths(-14), VigenciaDocumento.NoCaduca, "y/ana-anterior.pdf"),
                Documento.DeTrabajador(asignado.Id, general.Id, _hoy.AddMonths(-5), VigenciaDocumento.NoCaduca, "y/ana-anonimizado.pdf"),
                Documento.DeTrabajador(anonimizado.Id, general.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "y/iker.pdf"),
                Documento.DeEmpresa(propiaEliminada.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "y/anterior.pdf"),
            };
            contexto.Documentos.AddRange(documentos);
            await contexto.SaveChangesAsync();
            documentos[5].MarcarComoEliminado(_usuarioContratista);
            eliminado.MarcarComoEliminado(_usuarioContratista);
            // El de Ana de hace 14 meses quedó en el historial: el vigente (documentos[1]) ocupó su lugar.
            documentos[7].SustituirPor(documentos[1], MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            documentos[8].Anonimizar(DateTime.UtcNow);
            propiaEliminada.MarcarComoEliminado(_usuarioContratista);

            AutorizacionLecturaDocumental Conceder(
                ContratoAcceso contrato, Guid? destinatario = null, DateOnly? desde = null, DateOnly? hasta = null, bool incluyeEmpresa = true)
            {
                var a = AutorizacionLecturaDocumental.Conceder(
                    destinatario ?? _lector.Id, contrato.Id, incluyeEmpresa, desde ?? _hoy.AddDays(-10), hasta, _usuarioContratista, DateTime.UtcNow);
                contexto.AutorizacionesLecturaDocumental.Add(a);
                return a;
            }

            var vigente = Conceder(_vigente);
            Conceder(_sinVinculo);
            var revocada = Conceder(_revocada);
            Conceder(_caducada, hasta: _hoy.AddDays(-1));
            var otroDestinatario = Conceder(_otroDestinatario, destinatario: _tercero);
            foreach (var contrato in _bordes.Where(c => c != _vigente))
                Conceder(contrato);
            var sinEmpresa = Conceder(_sinEmpresa, incluyeEmpresa: false);
            _vigenciasAutorizacion.AddRange([
                (_autHastaHoy, Conceder(_autHastaHoy, hasta: _hoy)),
                (_autDesdeHoy, Conceder(_autDesdeHoy, desde: _hoy)),
                (_autDesdeManana, Conceder(_autDesdeManana, desde: _hoy.AddDays(1))),
            ]);
            await contexto.SaveChangesAsync();

            // Los mismos Trabajadores en cada autorización: solo la mitad que falta explica que no se lea.
            foreach (var a in new[] { vigente, revocada, otroDestinatario })
                contexto.AutorizacionesLecturaTrabajadores.AddRange(a.AsignarTrabajador(asignado.Id), a.AsignarTrabajador(eliminado.Id));
            contexto.AutorizacionesLecturaTrabajadores.Add(vigente.AsignarTrabajador(anonimizado.Id));
            foreach (var a in _vigenciasAutorizacion.Select(v => v.Autorizacion).Append(sinEmpresa))
                contexto.AutorizacionesLecturaTrabajadores.Add(a.AsignarTrabajador(asignado.Id));
            await contexto.SaveChangesAsync();
            revocada.Revocar(_usuarioContratista, DateTime.UtcNow);
            anonimizado.Anonimizar(DateTime.UtcNow);
            await contexto.SaveChangesAsync();

            _autorizacionM1 = vigente.Id;
            _ana = asignado.Id; _eva = eliminado.Id; _iker = anonimizado.Id;
            _deEmpresa = documentos[0].Id; _deTrabajador = documentos[1].Id; _deTrabajadorFuera = documentos[2].Id;
            _deTrabajadorEliminado = documentos[3].Id; _salud = documentos[4].Id; _eliminadoDoc = documentos[5].Id;
            _deContraparte = documentos[6].Id; _sustituido = documentos[7].Id; _anonimizadoDoc = documentos[8].Id;
            _deTrabajadorAnonimizado = documentos[9].Id; _deEmpresaPropiaEliminada = documentos[10].Id;
            _empresaPropia = propia.Id; _empresaPropiaEliminada = propiaEliminada.Id; _tipoDeEmpresa = deEmpresa.Id;
        }

        // B-09a2: lo que da lectura desde el corte. Y consiente, confirma a X (no a Z) y asigna a _vigente, en su Centro, a
        // los mismos tres Trabajadores que tenía su autorización M1 (Ana, Eva eliminada e Iker anonimizado), bajo el runtime
        // con el contexto firmado de Y. Las autorizaciones M1 de arriba se quedan: ya no dan lectura, y _sinEmpresa lo prueba.
        // _otroDestinatario lleva la asignación de Ana para W, no para X.
        await using (var contexto = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = ConsentimientoLecturaDocumental.Otorgar(_usuarioContratista, "v1", DateTime.UtcNow, _empresaPropia);
            contexto.ConsentimientosLecturaDocumental.Add(consentimiento);
            var confirmacion = ConfirmacionTenantTce.Confirmar(_lector.Id, _usuarioContratista, DateTime.UtcNow);
            contexto.ConfirmacionesTenantTce.Add(confirmacion);
            foreach (var trabajador in new[] { _ana, _eva, _iker })
                contexto.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                    _lector.Id, _vigente.Id, _vigente.CentroId, trabajador, _usuarioContratista, DateTime.UtcNow));
            contexto.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _tercero, _otroDestinatario.Id, _otroDestinatario.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
            (_consentimiento, _confirmacion) = (consentimiento.Id, confirmacion.Id);
        }

        // Las asignaciones nacen pendientes: el Tenant TCE las confirma para que den lectura (C4).
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Con_contrato_vigente_vinculado_y_autorizacion_vigente_devuelve_exactamente_el_alcance()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        var documentos = await lector.DocumentosAutorizadosAsync(_vigente.Id);

        documentos.Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa, _deTrabajador],
            "los de la Empresa propia, que salen con el consentimiento, y los del Trabajador asignado, y nada más");
        var deAna = documentos.Single(d => d.DocumentoId == _deTrabajador);
        (deAna.TrabajadorNombre, deAna.TrabajadorApellidos, deAna.TrabajadorDni, deAna.TipoDocumentoNombre)
            .Should().Be(("Ana", "Pérez", "12345678Z", "Formación PRL"));
        deAna.EstadoVigencia.Should().Be(EstadoVigenciaDocumento.VenceEnFecha);
        deAna.FechaVencimiento.Should().Be(_hoy.AddYears(1));
        documentos.Single(d => d.DocumentoId == _deEmpresa).TrabajadorId.Should().BeNull();

        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador))
            .Should().Be(new ArchivoInboundDto(_deTrabajador, _contratista.Id, "y/ana.pdf", false));
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deContraparte))
            .Should().BeNull("un Documento de una Empresa contraparte de Y no es de su Empresa propia");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _eliminadoDoc)).Should().BeNull("un Documento eliminado no se abre");

        var autorizacion = await lector.AutorizacionDelContratoAsync(_vigente.Id);
        autorizacion.Should().Be(new AutorizacionInboundDto(_vigente.Id, _vigente.FechaInicio, null, false, VigenteHoy: true, true, 1),
            "desde B-09a2 el amparo es el consentimiento de Y, del que X no recibe id ni fecha (ve su contrato), y de los tres Trabajadores asignados al contrato y su Centro solo " +
            "Ana se puede leer: Eva está eliminada e Iker anonimizado");
    }

    [Fact]
    public async Task Un_Documento_registrado_solo_con_sus_fechas_se_lee_cuando_tiene_archivo()
    {
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var tipo = await tec.Documentos.Where(d => d.Id == _deTrabajador).Select(d => d.TipoDocumentoId).SingleAsync();
        var registrado = Documento.DeTrabajador(_ana, tipo, _hoy.AddDays(-3), VigenciaDocumento.NoCaduca);
        tec.Documentos.Add(registrado);
        await tec.SaveChangesAsync();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(tce);

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Should().NotContain(d => d.DocumentoId == registrado.Id);
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, registrado.Id)).Should().BeNull();

        registrado.AdjuntarArchivo("y/ana-despues.pdf");
        await tec.SaveChangesAsync();

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Should().Contain(d => d.DocumentoId == registrado.Id);
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, registrado.Id))!.ArchivoUrl.Should().Be("y/ana-despues.pdf");
    }

    /// <summary>
    /// Demo P2: lo que deja en la base la subida del Tenant TEC a un requerimiento (<c>SubirDocumentoRequerimientoTecCommand</c>,
    /// que con un vigente propio del mismo tipo lo renueva). El Documento nuevo se escribe bajo el runtime con el contexto
    /// firmado del Tenant TEC, queda en su Tenant y es el que lee el Tenant TCE; el renovado sale del alcance. La composición
    /// del handler la prueban sus tests de Application; aquí, solo que el resultado llega a
    /// <c>app_inbound_documentos_autorizados</c>.
    /// </summary>
    [Fact]
    public async Task Un_documento_subido_por_el_Tenant_TEC_a_un_requerimiento_aparece_para_el_Tenant_TCE()
    {
        Guid subido;
        await using (var contexto = Contexto(_contratista.Id, _usuarioContratista))
        {
            var anterior = await contexto.Documentos.SingleAsync(d => d.Id == _deTrabajador);
            var nuevo = Documento.DeTrabajador(anterior.TrabajadorId!.Value, anterior.TipoDocumentoId, _hoy,
                VigenciaDocumento.VenceEl(_hoy.AddYears(2)), "y/ana-subido.pdf");
            contexto.Documentos.Add(nuevo);
            await contexto.SaveChangesAsync();
            anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            subido = nuevo.Id;
        }

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            var documentos = await lector.DocumentosAutorizadosAsync(_vigente.Id);
            documentos.Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa, subido],
                "el subido ocupa el lugar del que renovó, que sale del alcance");
            documentos.Single(d => d.DocumentoId == subido).FechaVencimiento.Should().Be(_hoy.AddYears(2));
            (await lector.ArchivoAutorizadoAsync(_vigente.Id, subido))
                .Should().Be(new ArchivoInboundDto(subido, _contratista.Id, "y/ana-subido.pdf", false),
                    "el Documento subido es del Tenant TEC, nunca del Tenant TCE que lo pide");
        }
    }

    [Fact]
    public async Task Un_tipo_de_categoria_especial_de_salud_nunca_aparece()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId)
            .Should().NotContain(_salud, "el reconocimiento médico del Trabajador asignado es CategoriaEspecialSalud");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _salud))
            .Should().BeNull("ni siquiera pidiéndolo por su identificador");
    }

    [Fact]
    public async Task Un_Documento_de_un_Trabajador_fuera_de_la_autorizacion_o_eliminado_no_aparece()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        var ids = (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId).ToList();
        ids.Should().NotContain(_deTrabajadorFuera, "su Trabajador no está asignado al contrato");
        ids.Should().NotContain(_deTrabajadorEliminado, "su Trabajador está asignado pero eliminado, y la FK de la fila hija no lo ve");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajadorFuera)).Should().BeNull();
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajadorEliminado)).Should().BeNull();
    }

    [Fact]
    public async Task Un_consentimiento_revocado_no_da_lectura_y_no_deja_traza()
    {
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Should().BeEmpty("la revocación corta la lectura desde ese instante");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador)).Should().BeNull("la revocación corta también la apertura");
        (await lector.AutorizacionDelContratoAsync(_vigente.Id)).Should().BeNull("sin consentimiento vigente no hay amparo que mostrar");
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty("una lectura que no se dio no deja traza");
    }

    [Fact]
    public async Task Una_asignacion_para_otro_Tenant_TCE_no_da_lectura_del_Trabajador_y_si_de_la_Empresa()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        (await lector.DocumentosAutorizadosAsync(_otroDestinatario.Id)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([_deEmpresa], "Y asignó a Ana a ese contrato para W, no para X");
        (await lector.ArchivoAutorizadoAsync(_otroDestinatario.Id, _deTrabajador)).Should().BeNull();
        (await lector.AutorizacionDelContratoAsync(_otroDestinatario.Id))!.Trabajadores.Should().Be(0);
    }

    [Fact]
    public async Task Sin_vinculo_o_con_el_contrato_cerrado_eliminado_o_futuro_no_hay_lectura()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        // Documentos y archivo exigen transacciones propias. Elegimos el inicio de mañana justo antes de leer.
        var manana = (await DiaDeLecturaAsync(contexto)).AddDays(1);

        foreach (var (contrato, motivo) in new[]
                 {
                     (_bordes.Single(c => c.FechaInicio == manana), "contrato que empieza mañana"),
                     (_sinVinculo, "sin vínculo"), (_cerrado, "contrato cerrado"), (_eliminado, "contrato eliminado"),
                 })
        {
            (await lector.DocumentosAutorizadosAsync(contrato.Id)).Should().BeEmpty(motivo);
            (await lector.ArchivoAutorizadoAsync(contrato.Id, _deEmpresa)).Should().BeNull(motivo);
            (await lector.ArchivoAutorizadoAsync(contrato.Id, _deTrabajador)).Should().BeNull(motivo);
            (await lector.AutorizacionDelContratoAsync(contrato.Id)).Should().BeNull(motivo);
        }

        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty("ninguna de esas llamadas dio lectura");
    }

    /// <summary>
    /// B-09a2 retira la autorización M1 como amparo: un contrato sin autorización M1, o con una caducada, lee la Empresa
    /// propia con el consentimiento de Y, y ningún Trabajador porque no hay asignación para ese contrato.
    /// </summary>
    [Fact]
    public async Task Sin_autorizacion_M1_o_con_una_caducada_se_lee_la_Empresa_y_ningun_Trabajador_sin_asignacion()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        foreach (var contrato in new[] { _sinAutorizacion, _caducada })
        {
            (await lector.DocumentosAutorizadosAsync(contrato.Id)).Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa]);
            (await lector.ArchivoAutorizadoAsync(contrato.Id, _deTrabajador)).Should().BeNull();
            (await lector.AutorizacionDelContratoAsync(contrato.Id))!.Trabajadores.Should().Be(0);
        }
    }

    [Fact]
    public async Task El_bloqueo_exige_el_Trabajador_del_original_legible_en_el_contrato()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        Task<bool> BloquearAsync(Guid origen, Guid contrato, Guid documento, Guid trabajador) =>
            contexto.Database.SqlQuery<bool>($"""
                SELECT public.app_inbound_bloquear_trabajador_del_documento({origen}, {contrato}, {documento}, {trabajador}) AS "Value"
                """).SingleAsync();

        (await BloquearAsync(_contratista.Id, _vigente.Id, _deTrabajador, _ana)).Should().BeTrue();
        (await BloquearAsync(_otroLector.Id, _vigente.Id, _deTrabajador, _ana)).Should().BeFalse();
        (await BloquearAsync(_contratista.Id, _cerrado.Id, _deTrabajador, _ana)).Should().BeFalse();
        (await BloquearAsync(_contratista.Id, _vigente.Id, _salud, _ana)).Should().BeFalse();
        (await BloquearAsync(_contratista.Id, _vigente.Id, _deTrabajador, _eva)).Should().BeFalse();
        (await BloquearAsync(_contratista.Id, _vigente.Id, _deEmpresa, _ana)).Should().BeFalse();
    }

    [Fact]
    public async Task Sin_contexto_firmado_las_funciones_documentales_responden_42501()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena), n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = _lector.Id });
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var lector = new LectorDocumentosInboundEnBase(contexto);

        foreach (var llamada in new Func<Task>[]
                 {
                     () => new LecturaPerfilAsignadoEnBase(contexto).LeerAsync(_vigente.Id, _ana, default),
                     () => lector.AutorizacionDelContratoAsync(_vigente.Id),
                     () => lector.DocumentosAutorizadosAsync(_vigente.Id),
                     () => lector.DocumentosAutorizadosAsync([_vigente.Id]),
                     () => lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador),
                     () => contexto.Database.SqlQuery<int>($"""
                         SELECT 1 AS "Value" FROM public.app_inbound_bloquear_fechas_documento({_vigente.Id}, {_deTrabajador}, NULL)
                         """).ToListAsync(),
                     () => contexto.Database.SqlQuery<int>($"""
                         SELECT 1 AS "Value" FROM public.app_inbound_bloquear_certificado_aptitud({_vigente.Id}, {_deTrabajador}, NULL)
                         """).ToListAsync(),
                     () => contexto.Database.SqlQuery<bool>($"""
                         SELECT public.app_inbound_bloquear_trabajador_del_documento({_contratista.Id}, {_vigente.Id}, {_deTrabajador}, {_ana}) AS "Value"
                         """).ToListAsync(),
                 })
        {
            (await llamada.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "«sin contexto» no es «sin autorización»");
        }
    }

    [Fact]
    public async Task Con_el_token_de_otro_Tenant_no_hay_lectura_aunque_la_GUC_diga_el_Tenant_lector()
    {
        await using var contexto = Contexto(_contratista.Id, _usuarioContratista);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Should().BeEmpty("el token es de Y y el contrato es de X");

        // La conexión puede escribir app.tenant_id, pero no firmar el contexto: el Tenant lector sale del token.
        await contexto.Database.OpenConnectionAsync();
        await contexto.Database.ExecuteSqlAsync($"SELECT set_config('app.tenant_id', {_lector.Id.ToString()}, false)");
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_setting('app.tenant_id') AS \"Value\"").SingleAsync())
            .Should().Be(_lector.Id.ToString(), "control: la GUC quedó con el Tenant lector");

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Should().BeEmpty("el Tenant lector sale del token firmado, no de la GUC ni de un parámetro");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador)).Should().BeNull();
        (await lector.AutorizacionDelContratoAsync(_vigente.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Cada_lectura_deja_su_fila_en_el_Tenant_propietario_y_el_runtime_no_puede_escribirla()
    {
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            await lector.AutorizacionDelContratoAsync(_vigente.Id);
            await lector.DocumentosAutorizadosAsync(_vigente.Id);
            await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador);
            await lector.ArchivoAutorizadoAsync(_vigente.Id, _salud);

            (await contexto.AccesosLecturaInbound.IgnoreQueryFilters().CountAsync())
                .Should().Be(0, "el registro vive en el Tenant propietario: RLS se lo oculta al lector");
        }

        var accesos = await AccesosEnElTenantPropietarioAsync();
        accesos.Select(a => (a.Tipo, a.DocumentoId)).Should().BeEquivalentTo(new (TipoAccesoLecturaInbound, Guid?)[]
        {
            (TipoAccesoLecturaInbound.Listado, null), (TipoAccesoLecturaInbound.Apertura, _deTrabajador),
        }, "consultar la autorización no lee Documentos, y una apertura denegada no deja fila");
        accesos.Should().AllSatisfy(a =>
        {
            a.TenantId.Should().Be(_contratista.Id);
            a.AutorizacionId.Should().BeNull("desde B-09a2 la traza no nace de una autorización M1");
            a.ConsentimientoId.Should().Be(_consentimiento);
            a.ContratoAccesoId.Should().Be(_vigente.Id);
            a.TenantLectorId.Should().Be(_lector.Id);
            a.TenantOrigenLectorId.Should().BeNull("el usuario lector es del propio Tenant lector, no de un Operador CAE externo");
            a.UsuarioId.Should().Be(_usuarioLector);
        });

        await using var runtime = Contexto(_contratista.Id, _usuarioContratista);
        var unAcceso = accesos[0].Id;
        foreach (var (escribir, que) in new (Func<Task<int>>, string)[]
                 {
                     (() => runtime.Database.ExecuteSqlInterpolatedAsync($"""
                         INSERT INTO "AccesosLecturaInbound" ("Id", "TenantId", "ConsentimientoId", "ContratoAccesoId", "TenantLectorId",
                             "UsuarioId", "Tipo", "MomentoUtc")
                         VALUES ({Guid.NewGuid()}, {_contratista.Id}, {_consentimiento}, {_vigente.Id}, {_lector.Id}, {_usuarioLector}, 'Listado', now());
                         """), "INSERT"),
                     (() => runtime.Database.ExecuteSqlAsync($"UPDATE \"AccesosLecturaInbound\" SET \"UsuarioId\" = {Guid.NewGuid()} WHERE \"Id\" = {unAcceso};"), "UPDATE"),
                     (() => runtime.Database.ExecuteSqlAsync($"DELETE FROM \"AccesosLecturaInbound\" WHERE \"Id\" = {unAcceso};"), "DELETE"),
                 })
        {
            (await escribir.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, $"cae_app_runtime no tiene {que} sobre el registro");
        }

        (await runtime.AccesosLecturaInbound.CountAsync()).Should().Be(2, "control positivo: el Tenant propietario lo lee bajo runtime");
    }

    // Las funciones de lectura calculan el día con el now() de su transacción.
    private static Task<DateOnly> DiaDeLecturaAsync(CaeManagerDbContext lectura) =>
        lectura.Database.SqlQueryRaw<DateOnly>("SELECT (now() AT TIME ZONE 'Europe/Madrid')::date AS \"Value\"").SingleAsync();

    [Fact]
    public async Task La_vigencia_del_contrato_en_SQL_coincide_con_VigenteEn_en_los_bordes()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        var hoy = await DiaDeLecturaAsync(contexto);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        _bordes.Select(c => c.VigenteEn(hoy)).Should().Contain(true).And.Contain(false, "control: hay bordes de los dos lados");
        foreach (var contrato in _bordes)
        {
            var vigenteEnSql = await lector.AutorizacionDelContratoAsync(contrato.Id) is not null;
            vigenteEnSql.Should().Be(contrato.VigenteEn(hoy),
                $"inicio {contrato.FechaInicio}, fin {contrato.FechaFin}, cierre {contrato.FechaCierreReal}, eliminado {contrato.EstaEliminado}, estado {contrato.Estado}, hoy {hoy}");
        }
    }

    [Fact]
    public async Task Las_funciones_cumplen_su_contrato_de_privilegios()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT p.proname,
                   p.prosecdef,
                   pg_get_userbyid(p.proowner),
                   array_to_string(p.proconfig, ';'),
                   pg_get_function_identity_arguments(p.oid),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE'),
                   p.proacl IS NULL OR EXISTS (SELECT 1 FROM aclexplode(p.proacl) a WHERE a.grantee = 0),
                   p.provolatile
            FROM pg_proc p
            WHERE p.proname LIKE 'app\_inbound\_%' AND p.pronamespace = 'public'::regnamespace
            ORDER BY p.proname;
            """, propietario);
        var funciones = new Dictionary<string, (bool Definer, string Propietario, string Config, string Argumentos, bool Runtime, bool Soporte, bool Aprovisionamiento, bool Public, char Volatilidad)>();
        await using (var lector = await orden.ExecuteReaderAsync())
        {
            while (await lector.ReadAsync())
                funciones[lector.GetString(0)] = (lector.GetBoolean(1), lector.GetString(2), lector.GetString(3), lector.GetString(4),
                    lector.GetBoolean(5), lector.GetBoolean(6), lector.GetBoolean(7), lector.GetBoolean(8), lector.GetChar(9));
        }

        var publicas = new Dictionary<string, string>
        {
            ["app_inbound_autorizacion_del_contrato"] = "p_contrato uuid",
            ["app_inbound_capas_de_proceso"] = "p_contratos uuid[], p_trabajadores uuid[]",
            ["app_inbound_perfil_asignado"] = "p_contrato uuid, p_trabajador uuid",
            ["app_inbound_documentos_autorizados_v2"] = "p_contrato uuid",
            ["app_inbound_documentos_autorizados_v3"] = "p_contrato uuid",
            ["app_inbound_bloquear_fechas_documento"] = "p_contrato uuid, p_documento uuid, p_archivo text",
            ["app_inbound_bloquear_certificado_aptitud"] = "p_contrato uuid, p_documento uuid, p_archivo text",
            ["app_inbound_bloquear_trabajador_del_documento"] = "p_tec uuid, p_contrato uuid, p_documento uuid, p_trabajador uuid",
            ["app_inbound_archivo_autorizado"] = "p_contrato uuid, p_documento uuid",
            ["app_inbound_apertura_sombra"] = "p_contrato uuid, p_documento uuid",
            ["app_inbound_cierre_reserva_sombra"] = "p_observacion uuid",
            ["app_inbound_registrar_sombra"] = "p_contrato uuid, p_documento uuid, p_archivo text, p_origen uuid, p_tipo uuid, p_huella text, p_emision date, p_vencimiento date, p_reglas text, p_motivo text",
            // Lectura inversa X-2 (demo Inbound, P0a): sin parámetros, el Tenant TEC sale del contexto firmado.
            ["app_inbound_tec_requerimientos"] = "",
            ["app_inbound_tec_requerimientos_perfil"] = "",
            ["app_inbound_tec_idiomas_formulario"] = "p_contrato uuid",
            ["app_inbound_tec_formulario"] = "p_contrato uuid, p_publicacion uuid, p_idioma text",
            // Lectura inversa X-2 (P0b): los veredictos, con la asignación Confirmada y el Trabajador vivo
            // (LecturaVeredictosTecPorAsignacion); su consumidor es ObtenerRequerimientosTecQuery.
            ["app_inbound_tec_veredictos_v2"] = "",
            ["app_inbound_tec_veredictos_v3"] = "",
            // Los documentos del Tenant TEC que un contrato no recibe, con el filtro de app_inbound_documentos_del_contrato.
            ["app_inbound_tec_documentos_para_otro"] = "",
            // Identificador, baja del Centro y cómputo de plazas de los contratos visibles para el Tenant TEC.
            ["app_inbound_tec_estado_centros"] = "",
            ["app_inbound_tec_veredictos_v4"] = "",
            ["app_inbound_tec_veredictos_v5"] = "",
            // Carné del Trabajador (AF-04): las credenciales que cada Tenant TCE emitió, también sin parámetros.
            ["app_inbound_tec_credenciales"] = "",
            // Mis ingresos (AF-15): solo el rango de fechas; el Tenant TEC sale del contexto firmado.
            ["app_inbound_tec_ingresos"] = "p_desde date, p_hasta date",
            // Asignación y corte (B-09a2): los contratos que vinculan al Tenant TEC del contexto y su decisión sobre uno.
            ["app_inbound_tec_contratos_vinculados"] = "",
            ["app_inbound_tec_decidir_contrato"] = "p_contrato uuid, p_aceptar boolean",
            // Quién lee mis documentos con el criterio de la lectura efectiva (hallazgo 11): si cada contrato vinculado da
            // lectura hoy por una Participación vigente; sin parámetros, el Tenant TEC sale del contexto firmado.
            ["app_inbound_tec_participacion_vigente"] = "",
            // Asignar Trabajadores (revisión Codex de la PR #483): si un contrato vinculado admite asignaciones; el id solo
            // filtra, el Tenant TEC sale del contexto firmado.
            ["app_inbound_tec_participacion_asignable"] = "p_contrato uuid",
            // Cotejo de CIF del alta de una Empresa contratista (B-07): solo el CIF; el Tenant TCE sale del contexto firmado.
            ["app_inbound_empresa_por_cif"] = "p_cif text",
            // Señal sin datos X-3 (B-21a): el tipo y el id del objeto; el Tenant TEC sale del contexto firmado y los Tenants
            // TCE los calcula la función con la condición de X-1.
            ["app_inbound_senalar"] = "p_tipo text, p_id uuid",
            // #184: el despachador de Sistema solo presenta el evento pendiente del Tenant TEC.
            ["app_inbound_recuperar_senal"] = "p_evento uuid",
            // IN-42 devuelve solo las evidencias confirmadas del lote del Tenant TCE firmado sin usuario, para ayer u hoy de Madrid.
            ["app_inbound_evidencias_confirmadas_para_caducidades"] = "p_evidencias uuid[], p_dia date",
            // Vínculo del contrato de acceso con el Tenant TEC por CIF (DN-1 (b)): el contrato y su Version; el Tenant TCE, el
            // Usuario y el CIF los toma la función.
            ["app_inbound_vincular_contrato_por_cif"] = "p_contrato uuid, p_version uuid",
            // Predicado del atajo (DN-1 (a)): solo el contrato de referencia; devuelve un booleano.
            ["app_inbound_tenant_tec_elegible_para_contrato"] = "p_referencia uuid",
            // Asignaciones confirmables, PR 2: la decisión del Tenant TCE sobre una asignación de su contrato y el cupo que lee el
            // Tenant TEC. El Tenant sale del contexto firmado; el contrato y la asignación no lo eligen.
            ["app_inbound_tce_decidir_asignacion"] = "p_contrato uuid, p_asignacion uuid, p_confirmar boolean, p_superar_cupo boolean",
            ["app_inbound_tce_asignaciones_confirmadas"] = "p_tec uuid, p_centro uuid, p_trabajador uuid",
            ["app_inbound_tce_asignaciones_confirmadas_para_cupo"] = "p_tec uuid, p_centro uuid, p_trabajador uuid",
            // Aviso antes de retirar una Participación (LimitaAccesoALaParticipacionDeLaEmpleadora): solo contratos del Tenant firmado.
            ["app_inbound_tce_acceso_por_participacion"] = "p_contrato uuid, p_participacion uuid",
            ["app_inbound_tce_coteja_salida"] = "p_entrada uuid, p_credencial uuid, p_serie integer, p_bloquear boolean",
            ["app_inbound_tce_coteja_identidad"] = "p_tec uuid, p_centro uuid, p_trabajador uuid, p_evidencia uuid",
            ["app_inbound_tce_trabajador_asignado"] = "p_contrato uuid, p_trabajador uuid",
            // Traza confirmada antes de entregar datos, PR 2 (AnadeLecturaAsignacionesConTestigo): la reserva del testigo y la
            // lectura de asignaciones que solo entrega filas contra una reserva confirmada del mismo actor y contrato. Su
            // consumidor es LectorAsignacionesContratoTceEnBase; el Tenant lector, el usuario y el Tenant de origen salen del
            // contexto firmado, y ni el tipo, ni el contrato, ni el Documento, ni el testigo los eligen.
            ["app_inbound_reservar_lectura"] = "p_tipo text, p_contrato uuid, p_documento uuid",
            ["app_inbound_tce_asignaciones_del_contrato_v2"] = "p_contrato uuid, p_testigo uuid",
            ["app_inbound_tce_asignaciones_pendientes"] = "p_contratos uuid[]",
            // Límites de Trabajadores (AnadeContratoGeneralYLimites): los que superaría una asignación del Tenant TEC a un contrato
            // suyo. El Tenant sale del contexto firmado.
            ["app_inbound_tec_limites_superados"] = "p_contrato uuid, p_trabajadores uuid[]",
            // B-29: la Información del Centro que lee el Tenant TEC, el PDF de una versión y su acuse. El Tenant TEC y el usuario
            // salen del contexto firmado; la versión no los elige. Las consume LectorInformacionCentroTecEnBase (PR 2).
            ["app_inbound_tec_informacion_centro"] = "",
            ["app_inbound_tec_archivo_informacion_centro"] = "p_version uuid",
            ["app_inbound_tec_acusar_informacion_centro"] = "p_version uuid, p_firmante_nombre text, p_firmante_cargo text",
            // Alta y corrección de Trabajadores del Tenant TEC por el Tenant TCE (EscrituraTrabajadoresPorTce, R1 a R5). El Tenant
            // TCE y el usuario salen del contexto firmado; la vía solo describe la fila de auditoría, no autoriza.
            ["app_inbound_tce_alta_trabajador"] = "p_contrato uuid, p_id uuid, p_nombre text, p_apellidos text, p_dni text, p_puesto text, p_tipo_contratacion integer, p_destinos uuid[], p_asignaciones uuid[], p_via text, p_via_id uuid, OUT resultado text, OUT destinos_pendientes uuid[]",
            ["app_inbound_tce_corregir_trabajador"] = "p_contrato uuid, p_trabajador uuid, p_version uuid, p_nombre text, p_apellidos text, p_dni text, p_puesto text, p_destinos uuid[], p_asignaciones uuid[], p_via text, p_via_id uuid, OUT resultado text, OUT destinos_pendientes uuid[]",
            ["app_inbound_tce_trabajadores_del_contrato"] = "p_contrato uuid, p_testigo uuid",
        };
        // SECURITY DEFINER sin consumidor en la aplicación (EndureceFuncionesDefinerInbound): existen con el mismo contrato que
        // las públicas, pero ningún rol de aplicación las ejecuta. Darles un consumidor es moverlas a «publicas» con la
        // autoridad que les falta (participación vigente, consentimiento o la regla de visibilidad del cupo).
        var sinConsumidor = new Dictionary<string, string>
        {
            ["app_inbound_tec_veredictos"] = "",
            ["app_inbound_documentos_autorizados"] = "p_contrato uuid",
            // AcotaLecturasYReferenciaInbound: solo la v2 exige una reserva confirmada antes de entregar las asignaciones.
            ["app_inbound_tce_asignaciones_del_contrato"] = "p_contrato uuid",
            // Consentimiento único (B-09a): qué Tenants TEC dejan leer al Tenant TCE; no exige participación vigente.
            ["app_inbound_tce_tenants_tec_con_lectura"] = "",
            // Asignaciones confirmables, PR 2: el cupo que leería el Tenant TEC; sin regla de visibilidad fijada.
            ["app_inbound_tec_cupo_contrato"] = "p_contrato uuid",
        };
        // Públicas por su forma (SECURITY DEFINER, contexto firmado), pero aún sin EXECUTE para ningún rol de aplicación.
        var publicasSinGrantTodavia = new Dictionary<string, string>
        {
            // IN-43b: puesto, Actividades y riesgos del perfil de los Trabajadores del contrato, con la condición de X-1. El
            // Tenant lector y el usuario salen del contexto firmado. Sin consumidor en producción, la función
            // permanece sin EXECUTE para cae_app_runtime (decisión del 2026-12-08).
            ["app_inbound_perfiles_del_contrato"] = "p_contrato uuid",
            // Índice de documentos por validar: solo Sistema en el ámbito del Tenant TCE. El GRANT llega con el proceso que concilia.
            ["app_inbound_documentos_para_indice"] = "p_contrato uuid",
        };
        var invocablesSinElevacion = new Dictionary<string, string>
        {
            ["app_inbound_perfiles_asignados"] = "p_contratos uuid[], p_trabajadores uuid[]",
            ["app_inbound_tec_copia_devolvible"] = "p_generacion uuid",
        };
        // Solo los disparadores consultan las aceptaciones sin depender de la visibilidad de quien edita.
        var disparadores = new[] { "app_inbound_orden_edicion_requisito", "app_inbound_comprobar_version_plantilla",
            "app_inbound_proteger_fin_asignacion" };
        var disparadoresElevados = new Dictionary<string, string>
        {
            // B095. Solo los disparadores cruzan la frontera para fijar el cierre y serializar el alta.
            ["app_inbound_fin_asignaciones_por_cierre"] = "",
            ["app_inbound_fin_al_asignar"] = "",
            ["app_inbound_enlazar_version"] = "",
            ["app_inbound_enlazar_evidencia"] = "",
            // Solo la invoca el disparador anterior, con su misma elevación.
            ["app_inbound_exigir_origen_evidencia"] =
                "p_tenant uuid, p_contrato uuid, p_origen uuid, p_documento uuid",
            ["app_inbound_impedir_edicion_original_validado"] = ""
        };
        var auxiliares = new[]
        {
            "app_inbound_tenant_contratista_del_contrato", "app_inbound_autorizacion_aplicable", "app_inbound_documentos_del_alcance",
            "app_inbound_nuevo_id", "app_inbound_lectura_del_contrato", "app_inbound_documentos_del_contrato",
            // La regla de elegibilidad del Tenant TEC que comparten el vínculo por CIF y el predicado del atajo.
            "app_inbound_tenant_tec_elegible",
            // IN-43b: C4 de un Trabajador (asignación vigente y Confirmada, sin baja ni anonimización), que comparten la
            // lectura del perfil y su señal.
            "app_inbound_trabajadores_del_contrato",
            // IN-43b: C4 más el perfil declarado en el Tenant TEC, el predicado único de la lectura del perfil y de su señal.
            "app_inbound_trabajadores_con_perfil_del_contrato",
            // EscrituraTrabajadoresPorTce: bloqueos, relación demostrable, asignación, límite de intentos y registro de la
            // escritura del Tenant TCE. Reciben el Tenant como argumento, así que ningún rol de aplicación puede llamarlas.
            "app_inbound_tce_bloquear_para_escribir", "app_inbound_tce_contrato_admite_escritura", "app_inbound_empresa_propia_unica",
            "app_inbound_tce_relacion_trabajador", "app_inbound_tce_destino_retirado", "app_inbound_tce_asignar_destinos",
            "app_inbound_tce_exigir_limite_dni", "app_inbound_tce_registrar", "app_inbound_tce_registrar_no_guardado",
            "app_inbound_tce_registrar_guardado",
            // Los tipos que pide un contrato de acceso, para la condición de lectura de app_inbound_documentos_del_contrato.
            "app_inbound_tipos_pedidos_del_contrato",
            // Si el certificado de aptitud se lee sin que el contrato lo pida: el único punto que lo decide.
            "app_inbound_certificado_aptitud_sin_pedir",
        };
        funciones.Keys.Should().BeEquivalentTo(
            publicas.Keys.Concat(sinConsumidor.Keys).Concat(publicasSinGrantTodavia.Keys).Concat(auxiliares)
                .Concat(invocablesSinElevacion.Keys).Concat(disparadores).Concat(disparadoresElevados.Keys),
            "toda función app_inbound_* se clasifica aquí según sus privilegios y su modo de ejecución, " +
            "en el mismo commit que la migración que la crea, la renombra o la borra: es la matriz de EXECUTE por rol de Inbound " +
            "(los invariantes sin lista de las SECURITY DEFINER están en PrivilegiosFuncionesInboundTests)");
        funciones["app_inbound_fin_asignaciones_por_cierre"].Propietario
            .Should().Be(funciones["app_inbound_documentos_autorizados"].Propietario);
        funciones["app_inbound_fin_al_asignar"].Propietario
            .Should().Be(funciones["app_inbound_documentos_autorizados"].Propietario);
        funciones["app_inbound_tce_coteja_identidad"].Propietario
            .Should().Be(funciones["app_inbound_tce_asignaciones_confirmadas"].Propietario);
        funciones["app_inbound_tce_asignaciones_pendientes"].Propietario
            .Should().Be(funciones["app_inbound_tce_asignaciones_del_contrato_v2"].Propietario);
        funciones["app_inbound_bloquear_trabajador_del_documento"].Propietario
            .Should().Be(funciones["app_inbound_bloquear_fechas_documento"].Propietario);
        funciones["app_inbound_bloquear_certificado_aptitud"].Propietario
            .Should().Be(funciones["app_inbound_bloquear_fechas_documento"].Propietario);
        funciones["app_inbound_bloquear_fechas_documento"].Propietario
            .Should().Be(funciones["app_inbound_documentos_autorizados"].Propietario);

        foreach (var (nombre, argumentos) in sinConsumidor.Concat(disparadoresElevados))
        {
            var f = funciones[nombre];
            f.Definer.Should().BeTrue($"{nombre}: SECURITY DEFINER");
            f.Propietario.Should().NotBe("cae_app_runtime");
            f.Config.Should().Be("search_path=pg_catalog, pg_temp", nombre);
            f.Argumentos.Should().Be(argumentos, nombre);
            (f.Runtime || f.Soporte || f.Aprovisionamiento || f.Public).Should().BeFalse(
                $"{nombre}: ningún rol de aplicación tiene EXECUTE");
            f.Volatilidad.Should().Be('v', nombre);
        }

        foreach (var (nombre, argumentos) in publicas.Concat(publicasSinGrantTodavia))
        {
            var f = funciones[nombre];
            f.Definer.Should().BeTrue($"{nombre}: SECURITY DEFINER");
            f.Propietario.Should().NotBe("cae_app_runtime");
            f.Config.Should().Be("search_path=pg_catalog, pg_temp", nombre);
            f.Argumentos.Should().Be(argumentos, $"{nombre}: ningún parámetro elige Tenant lector ni usuario");
            f.Runtime.Should().Be(publicas.ContainsKey(nombre), nombre);
            f.Soporte.Should().BeFalse(nombre);
            f.Aprovisionamiento.Should().BeFalse(nombre);
            f.Public.Should().BeFalse($"{nombre}: REVOKE ALL ... FROM PUBLIC");
            f.Volatilidad.Should().Be(nombre is "app_inbound_tce_asignaciones_confirmadas" or "app_inbound_tce_acceso_por_participacion"
                or "app_inbound_tce_asignaciones_confirmadas_para_cupo"
                or "app_inbound_cierre_reserva_sombra"
                or "app_inbound_tce_asignaciones_pendientes"
                or "app_inbound_capas_de_proceso" or "app_inbound_evidencias_confirmadas_para_caducidades" ? 's' : 'v', nombre);
        }

        foreach (var nombre in invocablesSinElevacion.Keys.Concat(disparadores))
        {
            var f = funciones[nombre];
            f.Definer.Should().BeFalse(nombre);
            f.Config.Should().Be("search_path=pg_catalog, pg_temp", nombre);
            f.Argumentos.Should().Be(invocablesSinElevacion.GetValueOrDefault(nombre, ""), nombre);
            f.Runtime.Should().Be(invocablesSinElevacion.ContainsKey(nombre), nombre);
            (f.Soporte || f.Aprovisionamiento || f.Public).Should().BeFalse(nombre);
            f.Volatilidad.Should().Be('v', nombre);
        }

        foreach (var nombre in auxiliares)
        {
            var f = funciones[nombre];
            f.Definer.Should().BeFalse($"{nombre}: corre como quien la llama, que solo puede ser una función pública ya elevada");
            f.Config.Should().Be("search_path=pg_catalog, pg_temp", nombre);
            (f.Runtime || f.Soporte || f.Aprovisionamiento || f.Public).Should().BeFalse($"{nombre}: solo la llama el propietario");
        }

        // El supuesto del que depende la migración: las tablas tienen FORCE ROW LEVEL SECURITY, así que un propietario
        // sin rolsuper ni rolbypassrls vería sus propias políticas y no leería nada del Tenant de Y. Las tres funciones
        // públicas fallan cerradas en ese caso (FalloCerradoLecturaInbound), en vez de confundirlo con «sin autorización».
        await using var propietarios = new NpgsqlCommand(
            """
            SELECT r.rolname, r.rolsuper OR r.rolbypassrls
            FROM pg_proc p JOIN pg_roles r ON r.oid = p.proowner
            WHERE p.proname LIKE 'app\_inbound\_%' AND p.pronamespace = 'public'::regnamespace;
            """, propietario);
        var saltaRls = new List<(string Rol, bool SaltaRls)>();
        await using (var lector = await propietarios.ExecuteReaderAsync())
        {
            while (await lector.ReadAsync())
                saltaRls.Add((lector.GetString(0), lector.GetBoolean(1)));
        }

        saltaRls.Should().HaveCount(funciones.Count);
        saltaRls.Should().AllSatisfy(p => p.SaltaRls.Should().BeTrue(
            $"{p.Rol} es propietario de las funciones app_inbound_* y debe tener rolsuper o rolbypassrls (FORCE ROW LEVEL SECURITY)"));
    }

    [Fact]
    public async Task La_migracion_de_fallo_cerrado_solo_anade_la_guardia_y_su_Down_solo_la_quita()
    {
        // El SQL de la migración sobre el catálogo ya migrado, dentro de una transacción: no depende de las migraciones
        // que lleguen después ni de que su Down funcione, y aun así reescribe los cuerpos reales, con su contexto firmado.
        var migracion = new FalloCerradoLecturaInbound();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        var protegidas = await FuncionesInboundAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, migracion.DownOperations.OfType<SqlOperation>().Single().Sql);
        var anteriores = await FuncionesInboundAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, migracion.UpOperations.OfType<SqlOperation>().Single().Sql);

        (await FuncionesInboundAsync(conexion, transaccion)).Should().Equal(protegidas);
        foreach (var (nombre, anterior) in anteriores)
        {
            var protegida = protegidas[nombre];
            anterior.PropietarioYPermisos.Should().Be(protegida.PropietarioYPermisos, nombre);
            anterior.Definicion.Should().NotContain("no evita la RLS", nombre);
            anterior.Definicion.Should().Contain("app_ctx_valido()", $"{nombre}: conserva la comprobación del contexto firmado");

            var inicio = protegida.Definicion.IndexOf("BEGIN", StringComparison.Ordinal) + "BEGIN".Length;
            protegida.Definicion[inicio..].TrimStart().Should().StartWith("IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles",
                $"{nombre}: la guardia va antes que cualquier lectura");
            var fin = protegida.Definicion.IndexOf("END IF;", inicio, StringComparison.Ordinal) + "END IF;".Length;
            protegida.Definicion.Remove(inicio, fin - inicio).Should().Be(anterior.Definicion, $"{nombre}: nada más cambia");
        }

        await transaccion.RollbackAsync();
    }

    [Theory]
    [InlineData("app_inbound_autorizacion_del_contrato(uuid)", "SELECT * FROM public.app_inbound_autorizacion_del_contrato(NULL)")]
    [InlineData("app_inbound_documentos_autorizados(uuid)", "SELECT * FROM public.app_inbound_documentos_autorizados(NULL)")]
    [InlineData("app_inbound_documentos_autorizados_v2(uuid)", "SELECT * FROM public.app_inbound_documentos_autorizados_v2(NULL)")]
    [InlineData("app_inbound_documentos_autorizados_v3(uuid)", "SELECT * FROM public.app_inbound_documentos_autorizados_v3(NULL)")]
    [InlineData("app_inbound_cierre_reserva_sombra(uuid)", "SELECT public.app_inbound_cierre_reserva_sombra(NULL)")]
    [InlineData("app_inbound_bloquear_fechas_documento(uuid,uuid,text)", "SELECT * FROM public.app_inbound_bloquear_fechas_documento(NULL, NULL, NULL)")]
    [InlineData("app_inbound_bloquear_certificado_aptitud(uuid,uuid,text)", "SELECT * FROM public.app_inbound_bloquear_certificado_aptitud(NULL, NULL, NULL)")]
    [InlineData("app_inbound_bloquear_trabajador_del_documento(uuid,uuid,uuid,uuid)", "SELECT public.app_inbound_bloquear_trabajador_del_documento(NULL, NULL, NULL, NULL)")]
    [InlineData("app_inbound_archivo_autorizado(uuid,uuid)", "SELECT * FROM public.app_inbound_archivo_autorizado(NULL, NULL)")]
    [InlineData("app_inbound_tec_requerimientos()", "SELECT * FROM public.app_inbound_tec_requerimientos()")]
    [InlineData("app_inbound_tec_requerimientos_perfil()", "SELECT * FROM public.app_inbound_tec_requerimientos_perfil()")]
    [InlineData("app_inbound_tec_documentos_para_otro()", "SELECT * FROM public.app_inbound_tec_documentos_para_otro()")]
    [InlineData("app_inbound_tec_idiomas_formulario(uuid)", "SELECT * FROM public.app_inbound_tec_idiomas_formulario(NULL)")]
    [InlineData("app_inbound_tec_formulario(uuid,uuid,text)", "SELECT * FROM public.app_inbound_tec_formulario(NULL,NULL,NULL)")]
    [InlineData("app_inbound_tec_veredictos()", "SELECT * FROM public.app_inbound_tec_veredictos()")]
    [InlineData("app_inbound_tec_veredictos_v2()", "SELECT * FROM public.app_inbound_tec_veredictos_v2()")]
    [InlineData("app_inbound_tec_veredictos_v3()", "SELECT * FROM public.app_inbound_tec_veredictos_v3()")]
    [InlineData("app_inbound_tec_estado_centros()", "SELECT * FROM public.app_inbound_tec_estado_centros()")]
    [InlineData("app_inbound_tec_veredictos_v4()", "SELECT * FROM public.app_inbound_tec_veredictos_v4()")]
    [InlineData("app_inbound_tec_veredictos_v5()", "SELECT * FROM public.app_inbound_tec_veredictos_v5()")]
    [InlineData("app_inbound_tec_credenciales()", "SELECT * FROM public.app_inbound_tec_credenciales()")]
    [InlineData("app_inbound_tce_asignaciones_confirmadas(uuid,uuid,uuid)", "SELECT * FROM public.app_inbound_tce_asignaciones_confirmadas(NULL, NULL, NULL)")]
    [InlineData("app_inbound_tce_coteja_salida(uuid,uuid,integer,boolean)", "SELECT public.app_inbound_tce_coteja_salida(NULL, NULL, NULL, false)")]
    [InlineData("app_inbound_tce_coteja_identidad(uuid,uuid,uuid,uuid)", "SELECT * FROM public.app_inbound_tce_coteja_identidad(NULL, NULL, NULL, NULL)")]
    [InlineData("app_inbound_tce_asignaciones_del_contrato(uuid)", "SELECT * FROM public.app_inbound_tce_asignaciones_del_contrato(NULL)")]
    [InlineData("app_inbound_tec_ingresos(date,date)", "SELECT * FROM public.app_inbound_tec_ingresos('2026-11-01', '2026-11-30')")]
    [InlineData("app_inbound_tce_tenants_tec_con_lectura()", "SELECT * FROM public.app_inbound_tce_tenants_tec_con_lectura()")]
    [InlineData("app_inbound_tec_contratos_vinculados()", "SELECT * FROM public.app_inbound_tec_contratos_vinculados()")]
    [InlineData("app_inbound_tec_decidir_contrato(uuid,boolean)", "SELECT public.app_inbound_tec_decidir_contrato(NULL, true)")]
    [InlineData("app_inbound_tec_participacion_vigente()", "SELECT * FROM public.app_inbound_tec_participacion_vigente()")]
    [InlineData("app_inbound_tec_participacion_asignable(uuid)", "SELECT * FROM public.app_inbound_tec_participacion_asignable(NULL)")]
    [InlineData("app_inbound_empresa_por_cif(text)", "SELECT * FROM public.app_inbound_empresa_por_cif('B10380194')")]
    [InlineData("app_inbound_senalar(text,uuid)", "SELECT public.app_inbound_senalar('DocumentoSubido', NULL)")]
    [InlineData("app_inbound_recuperar_senal(uuid)", "SELECT public.app_inbound_recuperar_senal(NULL)")]
    [InlineData("app_inbound_evidencias_confirmadas_para_caducidades(uuid[],date)", "SELECT public.app_inbound_evidencias_confirmadas_para_caducidades(NULL, NULL)")]
    [InlineData("app_inbound_vincular_contrato_por_cif(uuid,uuid)", "SELECT public.app_inbound_vincular_contrato_por_cif(NULL, NULL)")]
    [InlineData("app_inbound_tenant_tec_elegible_para_contrato(uuid)", "SELECT public.app_inbound_tenant_tec_elegible_para_contrato(NULL)")]
    [InlineData("app_inbound_tce_decidir_asignacion(uuid,uuid,boolean,boolean)", "SELECT public.app_inbound_tce_decidir_asignacion(NULL, NULL, true, false)")]
    [InlineData("app_inbound_tec_cupo_contrato(uuid)", "SELECT * FROM public.app_inbound_tec_cupo_contrato(NULL)")]
    [InlineData("app_inbound_capas_de_proceso(uuid[],uuid[])", "SELECT * FROM public.app_inbound_capas_de_proceso(NULL, NULL)")]
    [InlineData("app_inbound_perfil_asignado(uuid,uuid)", "SELECT * FROM public.app_inbound_perfil_asignado(NULL, NULL)")]
    [InlineData("app_inbound_perfiles_del_contrato(uuid)", "SELECT * FROM public.app_inbound_perfiles_del_contrato(NULL)")]
    [InlineData("app_inbound_documentos_para_indice(uuid)", "SELECT * FROM public.app_inbound_documentos_para_indice(NULL)")]
    [InlineData("app_inbound_tec_informacion_centro()", "SELECT * FROM public.app_inbound_tec_informacion_centro()")]
    [InlineData("app_inbound_tec_archivo_informacion_centro(uuid)", "SELECT * FROM public.app_inbound_tec_archivo_informacion_centro(NULL)")]
    [InlineData("app_inbound_tec_acusar_informacion_centro(uuid,text,text)", "SELECT public.app_inbound_tec_acusar_informacion_centro(NULL, NULL, NULL)")]
    [InlineData("app_inbound_reservar_lectura(text,uuid,uuid)", "SELECT public.app_inbound_reservar_lectura('Listado', NULL, NULL)")]
    [InlineData("app_inbound_tce_asignaciones_del_contrato_v2(uuid,uuid)", "SELECT * FROM public.app_inbound_tce_asignaciones_del_contrato_v2(NULL, NULL)")]
    [InlineData("app_inbound_tce_asignaciones_pendientes(uuid[])", "SELECT public.app_inbound_tce_asignaciones_pendientes(NULL)")]
    [InlineData("app_inbound_tec_limites_superados(uuid,uuid[])", "SELECT * FROM public.app_inbound_tec_limites_superados(NULL, NULL)")]
    [InlineData("app_inbound_tce_acceso_por_participacion(uuid,uuid)", "SELECT * FROM public.app_inbound_tce_acceso_por_participacion(NULL, NULL)")]
    [InlineData("app_inbound_tce_asignaciones_confirmadas_para_cupo(uuid,uuid,uuid)", "SELECT * FROM public.app_inbound_tce_asignaciones_confirmadas_para_cupo(NULL, NULL, NULL)")]
    [InlineData("app_inbound_tce_trabajador_asignado(uuid,uuid)", "SELECT public.app_inbound_tce_trabajador_asignado(NULL, NULL)")]
    public async Task Sin_propietario_que_evita_rls_la_lectura_falla_cerrada(string firma, string consulta)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await EjecutarAsync(conexion, transaccion, $"ALTER FUNCTION public.{firma} OWNER TO cae_app_runtime");

        await using var leer = new NpgsqlCommand(consulta, conexion, transaccion);
        var excepcion = await Assert.ThrowsAsync<PostgresException>(() => leer.ExecuteNonQueryAsync());

        excepcion.MessageText.Should().Contain("no evita la RLS").And.Contain("Tenant propietario");
        await transaccion.RollbackAsync();
    }

    private sealed record FuncionInbound(string Definicion, string PropietarioYPermisos);

    private static async Task<Dictionary<string, FuncionInbound>> FuncionesInboundAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion)
    {
        await using var comando = new NpgsqlCommand(
            """
            SELECT proname, pg_get_functiondef(oid), pg_get_userbyid(proowner) || ' ' || COALESCE(proacl::text, '')
            FROM pg_proc
            WHERE oid IN ('public.app_inbound_autorizacion_del_contrato(uuid)'::regprocedure,
                          'public.app_inbound_documentos_autorizados(uuid)'::regprocedure,
                          'public.app_inbound_archivo_autorizado(uuid,uuid)'::regprocedure)
            """, conexion, transaccion);
        var funciones = new Dictionary<string, FuncionInbound>();
        await using var filas = await comando.ExecuteReaderAsync();
        while (await filas.ReadAsync())
            funciones.Add(filas.GetString(0), new FuncionInbound(filas.GetString(1), filas.GetString(2)));
        funciones.Should().HaveCount(3);
        return funciones;
    }

    [Fact]
    public async Task Sin_confirmacion_o_con_un_rechazo_del_Tenant_TEC_el_Tenant_TCE_no_lee_y_con_la_confirmacion_vigente_si()
    {
        // B-09a y B-09a2: el fixture deja a Y con consentimiento y una confirmación vigente de X; X lee el contrato y Ana.
        async Task<List<Guid>> DocumentosAsync()
        {
            await using var contexto = Contexto(_lector.Id, _usuarioLector);
            return (await new LectorDocumentosInboundEnBase(contexto).DocumentosAutorizadosAsync(_vigente.Id))
                .Select(d => d.DocumentoId).ToList();
        }

        (await TenantsTecConLecturaAsync(_lector.Id, _usuarioLector)).Should().Equal([_contratista.Id], "control de partida");
        (await DocumentosAsync()).Should().BeEquivalentTo([_deEmpresa, _deTrabajador], "control de partida");

        // Cambiar de decisión: primero se cierra la vigente (una vigente por par en todo instante), luego la contraria.
        async Task<Guid> CambiarDecisionAsync(Guid vigenteId)
        {
            await using var contexto = Contexto(_contratista.Id, _usuarioContratista);
            var vigente = await contexto.ConfirmacionesTenantTce.SingleAsync(c => c.Id == vigenteId);
            var contraria = vigente.CambiarDecision(_usuarioContratista, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            contexto.ConfirmacionesTenantTce.Add(contraria);
            await contexto.SaveChangesAsync();
            return contraria.Id;
        }

        var rechazo = await CambiarDecisionAsync(_confirmacion);
        (await TenantsTecConLecturaAsync(_lector.Id, _usuarioLector)).Should().BeEmpty("el Tenant TEC rechazó al Tenant TCE");
        (await DocumentosAsync()).Should().BeEmpty("un rechazo del Tenant TEC corta también los Documentos del contrato");

        var confirmacion = await CambiarDecisionAsync(rechazo);
        (await TenantsTecConLecturaAsync(_lector.Id, _usuarioLector)).Should().Equal([_contratista.Id],
            "control: con consentimiento y confirmación vigente, el mismo contrato sí da lectura");
        (await DocumentosAsync()).Should().BeEquivalentTo([_deEmpresa, _deTrabajador]);
        (await TenantsTecConLecturaAsync(_otroLector.Id, _usuarioOtroLector)).Should().BeEmpty(
            "Y confirmó a X, no a Z, aunque Z también tenga un contrato Activo vinculado con Y");

        await CambiarDecisionAsync(confirmacion);
        (await TenantsTecConLecturaAsync(_lector.Id, _usuarioLector)).Should().BeEmpty(
            "una confirmación sustituida no da lectura aunque siga diciendo Confirmado");
        (await DocumentosAsync()).Should().BeEmpty("la sustituida tampoco abre los Documentos");

        // El runtime no reescribe la decisión ni toca una fila sustituida.
        await using (var contexto = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlAsync(
                    $"""UPDATE public."ConfirmacionesTenantTce" SET "Estado" = 'Confirmado' WHERE "Id" = {rechazo}"""))
                .Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            var segunda = (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlAsync(
                    $"""UPDATE public."ConfirmacionesTenantTce" SET "SustituidaEnUtc" = now() WHERE "Id" = {rechazo}"""))
                .Should().ThrowAsync<PostgresException>()).Which;
            segunda.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            segunda.MessageText.Should().Contain("ya no cambia", "lo rechaza el disparador, no un CHECK");
        }
    }

    // Sin consumidor y sin EXECUTE: la prueba de la confirmación la usa como testigo, con EXECUTE concedido en esta base.
    [Fact]
    public async Task El_Down_del_endurecimiento_devuelve_el_EXECUTE_solo_al_runtime_y_el_Up_lo_retira_a_todos()
    {
        // Sobre el catálogo ya migrado, en una transacción: privilegios reales (has_function_privilege y la ACL), no el texto.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        async Task<List<string>> PrivilegiosAsync()
        {
            await using var comando = new NpgsqlCommand(
                """
                SELECT p.oid::regprocedure::text || ' runtime=' || has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE')::text
                       || ' soporte=' || has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE')::text
                       || ' aprovisionamiento=' || has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE')::text
                       || ' public=' || (p.proacl IS NULL OR EXISTS (SELECT 1 FROM aclexplode(p.proacl) a WHERE a.grantee = 0))::text
                       || ' acl=' || COALESCE(p.proacl::text, '')
                  FROM pg_proc p
                 WHERE p.oid = ANY (@firmas::regprocedure[])
                 ORDER BY 1
                """, conexion, transaccion);
            comando.Parameters.AddWithValue("firmas", EndureceFuncionesDefinerInbound.SinConsumidor);
            var filas = new List<string>();
            await using var lector = await comando.ExecuteReaderAsync();
            while (await lector.ReadAsync())
                filas.Add(lector.GetString(0));
            return filas;
        }

        // LecturaVeredictosTecPorAsignacion, posterior, devolvió EXECUTE a los veredictos: se parte de lo que deja esta migración.
        foreach (var operacion in new LecturaVeredictosTecPorAsignacion().DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        var migracion = new EndureceFuncionesDefinerInbound();
        var conUp = await PrivilegiosAsync();
        conUp.Should().HaveCount(3).And.OnlyContain(
            f => f.Contains(" runtime=false soporte=false aprovisionamiento=false public=false "), "control: el catálogo migrado");

        foreach (var operacion in migracion.DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        var conDown = await PrivilegiosAsync();
        conDown.Should().HaveCount(3).And.OnlyContain(
            f => f.Contains(" runtime=true soporte=false aprovisionamiento=false public=false "),
            "el Down vuelve al privilegio con que las creó su migración: EXECUTE solo para cae_app_runtime");
        // La misma ACL que una vecina creada igual (REVOKE ALL a PUBLIC y a los otros roles, GRANT al runtime) y que esta
        // migración no retira: los ingresos.
        await using (var vecina = new NpgsqlCommand(
                         "SELECT p.proacl::text FROM pg_proc p WHERE p.oid = 'public.app_inbound_tec_ingresos(date,date)'::regprocedure",
                         conexion, transaccion))
        {
            var aclVecina = (string)(await vecina.ExecuteScalarAsync())!;
            conDown.Should().OnlyContain(f => f.EndsWith(" acl=" + aclVecina, StringComparison.Ordinal), aclVecina);
        }

        foreach (var operacion in migracion.UpOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        (await PrivilegiosAsync()).Should().Equal(conUp, "el Up vuelve a dejar exactamente la ACL del catálogo migrado");
        foreach (var operacion in migracion.DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        (await PrivilegiosAsync()).Should().Equal(conDown, "y el Down, la de antes del Up");

        await transaccion.RollbackAsync();
    }

    private async Task<List<Guid>> TenantsTecConLecturaAsync(Guid tenantTce, Guid usuario)
    {
        await FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(_cadena, FuncionesInboundSinConsumidorDePrueba.TenantsTecConLectura);
        await using var contexto = Contexto(tenantTce, usuario);
        return await contexto.Database.SqlQueryRaw<Guid>(
            """SELECT "TenantTecId" AS "Value" FROM public.app_inbound_tce_tenants_tec_con_lectura()""").ToListAsync();
    }

    private static async Task EjecutarAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
        await comando.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Un_Documento_sustituido_no_se_lista_ni_se_abre_y_el_vigente_si()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        var ids = (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId).ToList();
        ids.Should().Contain(_deTrabajador, "control: el vigente de Ana, que ocupó el lugar del anterior, sí se lee");
        ids.Should().NotContain(_sustituido, "el de hace 14 meses está en el historial (SustituidoEnUtc), como en DocumentoOperativo");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _sustituido)).Should().BeNull("ni siquiera pidiéndolo por su identificador");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador)).Should().NotBeNull("control positivo de la apertura");
    }

    /// <summary>
    /// D-12 y D-12.2 en la base: <c>app_inbound_documentos_autorizados</c> marca <c>SubidoPorQuienLee</c> cuando el usuario del
    /// contexto firmado coincide con el usuario efectivo o con el Actor real del autor de la versión; un autor nulo (D-12.1)
    /// y cualquier otra persona no la encienden. Son todas las combinaciones que la función puede evaluar: del lado de quien
    /// lee solo ve <c>app_ctx_usuario_id()</c> (la impersonación la cierra el handler, ver GuardaD12).
    /// </summary>
    [Fact]
    public async Task La_marca_de_D12_compara_quien_lee_con_los_dos_autores_de_la_version_y_un_autor_nulo_no_la_enciende()
    {
        var otraPersona = Guid.NewGuid();
        Guid efectivoYReal, soloEfectivo, soloReal, sinAutor, deOtro;
        await using (var contexto = Contexto(_contratista.Id))
        {
            var base_ = await contexto.Documentos.SingleAsync(d => d.Id == _deTrabajador);
            Documento Version(AutorVersionDocumento autor, string archivo) => Documento.DeTrabajador(
                base_.TrabajadorId!.Value, base_.TipoDocumentoId, _hoy.AddDays(-3), VigenciaDocumento.NoCaduca, archivo, autor: autor);
            var documentos = new[]
            {
                Version(AutorVersionDocumento.Persona(_usuarioLector, _usuarioLector), "y/d12-efectivo-y-real.pdf"),
                // Subido bajo impersonación: el lector era el usuario efectivo y otra persona el Actor real…
                Version(AutorVersionDocumento.Persona(_usuarioLector, otraPersona), "y/d12-solo-efectivo.pdf"),
                // …o al revés: el lector era el Actor real y actuaba como otra persona.
                Version(AutorVersionDocumento.Persona(otraPersona, _usuarioLector), "y/d12-solo-real.pdf"),
                Version(AutorVersionDocumento.Desconocido, "y/d12-sin-autor.pdf"),
                Version(AutorVersionDocumento.Persona(otraPersona, otraPersona), "y/d12-de-otro.pdf"),
            };
            contexto.Documentos.AddRange(documentos);
            await contexto.SaveChangesAsync();
            (efectivoYReal, soloEfectivo, soloReal, sinAutor, deOtro) =
                (documentos[0].Id, documentos[1].Id, documentos[2].Id, documentos[3].Id, documentos[4].Id);
        }

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var marcas = (await new LectorDocumentosInboundEnBase(contexto).DocumentosAutorizadosAsync(_vigente.Id))
                .ToDictionary(d => d.DocumentoId, d => d.SubidoPorQuienLee);

            marcas[efectivoYReal].Should().BeTrue("quien lee es el usuario efectivo y el Actor real del autor");
            marcas[soloEfectivo].Should().BeTrue("quien lee es el usuario efectivo del autor (D-12.2)");
            marcas[soloReal].Should().BeTrue("quien lee es el Actor real del autor (D-12.2)");
            marcas[sinAutor].Should().BeFalse("un autor nulo se puede validar (D-12.1)");
            marcas[deOtro].Should().BeFalse("lo subió otra persona");
            marcas[_deTrabajador].Should().BeFalse("las versiones sembradas sin autor tampoco la encienden");
        }

        // Las mismas versiones, leídas por otraPersona: la marca depende de quién firma el contexto, y otraPersona es uno
        // de los dos autores de soloEfectivo (Actor real) y de soloReal (usuario efectivo), así que en esas también se enciende.
        await using (var contexto = Contexto(_lector.Id, otraPersona))
        {
            var marcas = (await new LectorDocumentosInboundEnBase(contexto).DocumentosAutorizadosAsync(_vigente.Id))
                .ToDictionary(d => d.DocumentoId, d => d.SubidoPorQuienLee);
            marcas[efectivoYReal].Should().BeFalse("otraPersona no es ninguno de sus dos autores");
            marcas[soloEfectivo].Should().BeTrue("otraPersona es el Actor real del autor (D-12.2)");
            marcas[soloReal].Should().BeTrue("otraPersona es el usuario efectivo del autor (D-12.2)");
            marcas[sinAutor].Should().BeFalse("un autor nulo se puede validar (D-12.1)");
            marcas[deOtro].Should().BeTrue("ahora quien lee es quien lo subió");
        }

        // Y leídas por una tercera persona que no es autora de ninguna, ninguna lleva la marca.
        await using (var contexto = Contexto(_lector.Id, Guid.NewGuid()))
        {
            var marcas = (await new LectorDocumentosInboundEnBase(contexto).DocumentosAutorizadosAsync(_vigente.Id))
                .ToDictionary(d => d.DocumentoId, d => d.SubidoPorQuienLee);
            new[] { efectivoYReal, soloEfectivo, soloReal, sinAutor, deOtro }.Select(id => marcas[id])
                .Should().AllSatisfy(m => m.Should().BeFalse(), "quien lee no subió ninguna de estas versiones");
        }
    }

    /// <summary>
    /// B-09a2 sustituye la prueba de <c>IncluyeDocumentosEmpresa</c>: la autorización M1 de <c>_sinEmpresa</c> asigna a Ana y
    /// excluye la Empresa, y ya no manda en nada. Se lee la Empresa propia (el consentimiento la incluye siempre) y no Ana,
    /// porque Y no la asignó a ese contrato.
    /// </summary>
    [Fact]
    public async Task Una_autorizacion_M1_ya_no_decide_la_lectura_ni_de_la_Empresa_ni_de_sus_Trabajadores()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        (await lector.DocumentosAutorizadosAsync(_sinEmpresa.Id)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([_deEmpresa], "la Empresa sale por el consentimiento y Ana no está asignada a este contrato");
        (await lector.ArchivoAutorizadoAsync(_sinEmpresa.Id, _deTrabajador)).Should().BeNull("Ana solo estaba en la autorización M1");
        (await lector.AutorizacionDelContratoAsync(_sinEmpresa.Id)).Should().Be(
            new AutorizacionInboundDto(_sinEmpresa.Id, _sinEmpresa.FechaInicio, null, false, true, true, 0));
    }

    [Fact]
    public async Task Un_Documento_anonimizado_de_un_Trabajador_anonimizado_o_de_una_Empresa_propia_eliminada_no_aparece()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        var ids = (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId).ToList();
        foreach (var (documento, motivo) in new[]
                 {
                     (_anonimizadoDoc, "Documento anonimizado"), (_deTrabajadorAnonimizado, "Trabajador asignado pero anonimizado"),
                     (_deEmpresaPropiaEliminada, "Empresa propia eliminada"),
                 })
        {
            ids.Should().NotContain(documento, motivo);
            (await lector.ArchivoAutorizadoAsync(_vigente.Id, documento)).Should().BeNull(motivo);
        }
    }

    // EP-6. Solo la Empresa propia elegida, mientras siga viva y la autorización esté vigente.
    [Fact]
    public async Task Con_una_unica_Empresa_propia_en_el_Tenant_contratista_se_leen_sus_Documentos_de_Empresa()
    {
        // Control positivo: la Empresa propia eliminada del fixture deja de ser propia, así que Y tiene exactamente una.
        await EmpresaDejaDeSerPropiaAsync(_empresaPropiaEliminada);
        (await EmpresasPropiasDelContratistaAsync()).Should().Equal([(_empresaPropia, false)],
            "precondición: Y tiene una sola Empresa propia, y no está eliminada");

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([_deEmpresa, _deTrabajador], "el de su única Empresa propia y el del Trabajador asignado");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deEmpresa))
            .Should().Be(new ArchivoInboundDto(_deEmpresa, _contratista.Id, "y/empresa.pdf", false));
    }

    [Fact]
    public async Task La_eleccion_no_se_desplaza_a_la_hermana_si_la_elegida_deja_de_ser_propia()
    {
        var hermana = await AnadirEmpresaPropiaConDocumentoAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([_deEmpresa, _deTrabajador]);
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, hermana)).Should().BeNull();
        (await lector.AutorizacionDelContratoAsync(_vigente.Id))!.IncluyeDocumentosEmpresa.Should().BeTrue();

        await EmpresaDejaDeSerPropiaAsync(_empresaPropia);
        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId).Should().Equal(_deTrabajador);
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deEmpresa)).Should().BeNull();
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, hermana)).Should().BeNull();
        (await lector.AutorizacionDelContratoAsync(_vigente.Id))!.IncluyeDocumentosEmpresa.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_eleccion_no_se_lee_ningun_Documento_de_Empresa_y_si_los_de_Trabajador()
    {
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await tec.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
            tec.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_usuarioContratista, "v1", DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }

        await using (var unico = Contexto(_lector.Id, _usuarioLector))
        {
            var lectura = new LectorDocumentosInboundEnBase(unico);
            (await lectura.ArchivoAutorizadoAsync(_vigente.Id, _deEmpresa)).Should().BeNull("tampoco se deduce la única");
        }

        var deLaHermana = await AnadirEmpresaPropiaConDocumentoAsync();
        (await EmpresasPropiasDelContratistaAsync()).Count(e => !e.Eliminada).Should().Be(2,
            "precondición: Y tiene dos Empresas propias no eliminadas, la del fixture y la sociedad hermana");

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([_deTrabajador],
                "la autorización no dice cuál de las dos expone: ninguna (falla cerrado), y el Trabajador asignado sigue");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deEmpresa)).Should().BeNull("tampoco se abre el de la primera Empresa propia");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, deLaHermana)).Should().BeNull("ni el de la sociedad hermana");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador)).Should().NotBeNull("control: el del Trabajador asignado se abre");
        (await lector.AutorizacionDelContratoAsync(_vigente.Id))!.IncluyeDocumentosEmpresa
            .Should().BeFalse("el consentimiento no contiene elección");
    }

    [Fact]
    public async Task Con_dos_Empresas_propias_y_una_eliminada_cuenta_una_y_se_leen_los_de_la_activa()
    {
        // El fixture tal cual: la Empresa propia y la anterior, eliminada.
        (await EmpresasPropiasDelContratistaAsync()).Should().Equal([(_empresaPropia, false), (_empresaPropiaEliminada, true)],
            "precondición: dos Empresas propias en Y, una de ellas eliminada");

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([_deEmpresa, _deTrabajador], "la eliminada no cuenta: queda una y se leen los suyos");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deEmpresa)).Should().NotBeNull("se abre el de la activa");
        (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deEmpresaPropiaEliminada)).Should().BeNull("y no el de la eliminada");
    }

    [Fact]
    public async Task La_migracion_de_Empresa_propia_unica_solo_anade_el_recuento_y_su_Down_solo_lo_quita()
    {
        // Como la de fallo cerrado: el SQL de la migración sobre el catálogo ya migrado, dentro de una transacción.
        var migracion = new LecturaInboundEmpresaPropiaUnica();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        var vigente = await DelAlcanceAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, migracion.DownOperations.OfType<SqlOperation>().Single().Sql);
        var anterior = await DelAlcanceAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, migracion.UpOperations.OfType<SqlOperation>().Single().Sql);

        (await DelAlcanceAsync(conexion, transaccion)).Should().Be(vigente, "el Up deja la función como la deja la migración");
        anterior.PropietarioYPermisos.Should().Be(vigente.PropietarioYPermisos, "CREATE OR REPLACE conserva propietario y privilegios");
        RecuentoDeEmpresasPropias.Matches(vigente.Definicion).Should().HaveCount(1, "la rama de Empresa exige una única Empresa propia");
        anterior.Definicion.Should().NotContain("count(*)", "el Down vuelve a la versión de AnadeEvidenciasInbound");
        RecuentoDeEmpresasPropias.Replace(vigente.Definicion, "").Should().Be(anterior.Definicion,
            "fuera del recuento, el cuerpo, la firma, el lenguaje, la volatilidad y el search_path son los mismos");

        await transaccion.RollbackAsync();
    }

    private static readonly Regex RecuentoDeEmpresasPropias = new(
        @"\s+AND \(SELECT count\(\*\) FROM public\.""Empresas"" e2\s+WHERE e2\.""TenantId"" = p_tenant AND e2\.""EsPropia"" AND NOT e2\.""EstaEliminado""\) = 1",
        RegexOptions.CultureInvariant);

    private static async Task<FuncionInbound> DelAlcanceAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion)
    {
        await using var comando = new NpgsqlCommand(
            """
            SELECT pg_get_functiondef(oid), pg_get_userbyid(proowner) || ' ' || COALESCE(proacl::text, '')
            FROM pg_proc
            WHERE oid = 'public.app_inbound_documentos_del_alcance(uuid,uuid,boolean)'::regprocedure
            """, conexion, transaccion);
        await using var fila = await comando.ExecuteReaderAsync();
        (await fila.ReadAsync()).Should().BeTrue();
        return new FuncionInbound(fila.GetString(0), fila.GetString(1));
    }

    private async Task<List<(Guid Id, bool Eliminada)>> EmpresasPropiasDelContratistaAsync()
    {
        // Identidad propietaria: ve también las eliminadas, que el filtro de EF ocultaría.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            SELECT "Id", "EstaEliminado" FROM public."Empresas"
             WHERE "TenantId" = @tenant AND "EsPropia"
             ORDER BY "EstaEliminado", "Id"
            """, conexion);
        comando.Parameters.AddWithValue("tenant", _contratista.Id);
        var empresas = new List<(Guid Id, bool Eliminada)>();
        await using var filas = await comando.ExecuteReaderAsync();
        while (await filas.ReadAsync())
            empresas.Add((filas.GetGuid(0), filas.GetBoolean(1)));
        return empresas;
    }

    private async Task EmpresaDejaDeSerPropiaAsync(Guid empresa)
    {
        // El dominio no tiene la operación inversa de EsPropia; para el control positivo basta con la columna.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """UPDATE public."Empresas" SET "EsPropia" = false WHERE "TenantId" = @tenant AND "Id" = @empresa""", conexion);
        comando.Parameters.AddWithValue("tenant", _contratista.Id);
        comando.Parameters.AddWithValue("empresa", empresa);
        (await comando.ExecuteNonQueryAsync()).Should().Be(1);
    }

    /// <summary>Una segunda Empresa propia no eliminada en Y (la ampliación de grupo de D-P11), con un Documento de Empresa.</summary>
    private async Task<Guid> AnadirEmpresaPropiaConDocumentoAsync()
    {
        await using var contexto = Contexto(_contratista.Id);
        var hermana = new Empresa("Sociedad hermana de la contratista", "B10380236");
        contexto.Empresas.Add(hermana);
        await contexto.SaveChangesAsync();
        var documento = Documento.DeEmpresa(hermana.Id, _tipoDeEmpresa, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "y/hermana.pdf");
        contexto.Documentos.Add(documento);
        await contexto.SaveChangesAsync();
        return documento.Id;
    }

    /// <summary>
    /// B-09a2: la vigencia de una autorización M1 ya no abre ni cierra nada. Con sus bordes (hasta hoy, desde hoy, desde
    /// mañana) los tres contratos leen igual: la Empresa por el consentimiento y ningún Trabajador sin asignación.
    /// </summary>
    [Fact]
    public async Task Los_bordes_de_la_vigencia_de_una_autorizacion_M1_ya_no_cambian_la_lectura()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        _vigenciasAutorizacion.Select(v => v.Autorizacion.VigenteEn(_hoy)).Should().Equal(
            [true, true, false], "control: VigenciaHasta = hoy y VigenciaDesde = hoy son vigentes; VigenciaDesde = mañana no");
        foreach (var (contrato, autorizacion) in _vigenciasAutorizacion)
        {
            var bordes = $"desde {autorizacion.VigenciaDesde}, hasta {autorizacion.VigenciaHasta}, hoy {_hoy}";
            (await lector.DocumentosAutorizadosAsync(contrato.Id)).Select(d => d.DocumentoId)
                .Should().BeEquivalentTo([_deEmpresa], $"listado: {bordes}");
            (await lector.ArchivoAutorizadoAsync(contrato.Id, _deTrabajador)).Should().BeNull($"apertura: {bordes}");
            (await lector.AutorizacionDelContratoAsync(contrato.Id))!.VigenteHoy.Should().BeTrue($"VigenteHoy: {bordes}");
        }
    }

    [Fact]
    public async Task Con_un_usuario_de_un_Operador_CAE_externo_la_traza_guarda_su_Tenant_de_origen()
    {
        var operadorExterno = Guid.NewGuid();
        await using (var contexto = Contexto(_lector.Id, usuarioActual: new CurrentUserServiceFalso(_usuarioLector, Roles.GestorCae, tenantOrigenId: operadorExterno)))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Should().NotBeEmpty("control: la lectura se dio");
            (await lector.DocumentosAutorizadosAsync([_vigente.Id])).Should().ContainKey(_vigente.Id);
            await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador);
        }

        var accesos = await AccesosEnElTenantPropietarioAsync();
        accesos.Select(a => a.Tipo).Should().BeEquivalentTo(
            [TipoAccesoLecturaInbound.Listado, TipoAccesoLecturaInbound.Listado, TipoAccesoLecturaInbound.Apertura]);
        accesos.Should().AllSatisfy(a =>
        {
            a.TenantLectorId.Should().Be(_lector.Id, "el Tenant beneficiario sobre el que opera");
            a.TenantOrigenLectorId.Should().Be(operadorExterno, "el Tenant del Operador CAE externo al que pertenece el usuario");
            a.UsuarioId.Should().Be(_usuarioLector);
        });
    }

    [Fact]
    public async Task Con_un_contexto_firmado_sin_usuario_las_funciones_documentales_responden_42501()
    {
        await using var contexto = Contexto(_lector.Id, usuarioActual: new CurrentUserServiceFalso(null, Roles.Administrador, tenantOrigenId: _lector.Id));
        (await contexto.Database.SqlQueryRaw<bool>("SELECT COALESCE(app_ctx_valido(), false) AND app_ctx_tenant_id() IS NOT NULL AS \"Value\"").SingleAsync())
            .Should().BeTrue("control: el contexto está firmado y lleva Tenant; solo falta el usuario");
        var lector = new LectorDocumentosInboundEnBase(contexto);

        foreach (var llamada in new Func<Task>[]
                 {
                     () => new LecturaPerfilAsignadoEnBase(contexto).LeerAsync(_vigente.Id, _ana, default),
                     () => lector.AutorizacionDelContratoAsync(_vigente.Id),
                     () => lector.DocumentosAutorizadosAsync(_vigente.Id),
                     () => lector.DocumentosAutorizadosAsync([_vigente.Id]),
                     () => lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador),
                     () => contexto.Database.SqlQuery<int>($"""
                         SELECT 1 AS "Value" FROM public.app_inbound_bloquear_fechas_documento({_vigente.Id}, {_deTrabajador}, NULL)
                         """).ToListAsync(),
                     () => contexto.Database.SqlQuery<bool>($"""
                         SELECT public.app_inbound_bloquear_trabajador_del_documento({_contratista.Id}, {_vigente.Id}, {_deTrabajador}, {_ana}) AS "Value"
                         """).ToListAsync(),
                 })
        {
            (await llamada.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "sin usuario no hay a quién atribuir la lectura");
        }

        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_tercer_Tenant_vinculado_por_su_cuenta_con_la_Empresa_contratista_no_lee_nada()
    {
        await using var contexto = Contexto(_otroLector.Id, _usuarioOtroLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        foreach (var (contrato, motivo) in new[]
                 {
                     (_deOtroLector.Id, "su propio contrato, vigente y vinculado con Y, pero Y no autorizó nada a Z"),
                     (_vigente.Id, "el contrato de X, que no es de Z"),
                 })
        {
            (await lector.AutorizacionDelContratoAsync(contrato)).Should().BeNull(motivo);
            (await lector.DocumentosAutorizadosAsync(contrato)).Should().BeEmpty(motivo);
            (await lector.DocumentosAutorizadosAsync([contrato])).Should().BeEmpty(motivo);
            (await lector.ArchivoAutorizadoAsync(contrato, _deTrabajador)).Should().BeNull(motivo);
            (await contexto.Database.SqlQuery<bool>($"""
                SELECT public.app_inbound_bloquear_trabajador_del_documento({_contratista.Id}, {contrato}, {_deTrabajador}, {_ana}) AS "Value"
                """).SingleAsync()).Should().BeFalse(motivo);
        }

        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty("ninguna de esas llamadas dio lectura");
    }

    [Fact]
    public async Task La_consulta_de_autorizacion_puede_llamarse_sin_guarda_porque_no_deja_traza()
    {
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var comando = new NpgsqlCommand(
                "SELECT pg_get_functiondef('public.app_inbound_autorizacion_del_contrato(uuid)'::regprocedure);",
                conexion);
            var definicion = Assert.IsType<string>(await comando.ExecuteScalarAsync());
            definicion.Should().Contain("RETURN QUERY", "control: el catálogo devuelve el cuerpo de la función desplegada");
            definicion.Should().NotContain("AccesosLecturaInbound").And.NotMatchRegex(@"(?i)\bINSERT\b",
                "el adaptador llama a esta función sin la guarda de transacción");
        }

        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            (await lector.AutorizacionDelContratoAsync(_vigente.Id)).Should().NotBeNull("control: la llamada bajo runtime tiene éxito");
        }

        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty(
            "una consulta de autorización con éxito tampoco deja traza por medio de una función auxiliar");
    }

    [Fact]
    public async Task Dentro_de_una_transaccion_las_lecturas_con_traza_se_rechazan_antes_de_llamar_a_la_base()
    {
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            await using (var transaccion = await contexto.Database.BeginTransactionAsync())
            {
                (await lector.AutorizacionDelContratoAsync(_vigente.Id)).Should().NotBeNull("control: la consulta sin traza sí se permite");
                await FluentActions.Awaiting(() => lector.DocumentosAutorizadosAsync(_vigente.Id))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*transacción*");
                await FluentActions.Awaiting(() => lector.DocumentosAutorizadosAsync([_vigente.Id]))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*transacción*");
                await FluentActions.Awaiting(() => lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*transacción*");
                await transaccion.RollbackAsync();
            }

            using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                await FluentActions.Awaiting(() => lector.DocumentosAutorizadosAsync(_vigente.Id))
                    .Should().ThrowAsync<InvalidOperationException>("también una transacción ambiental, en la que Npgsql se alista");
                await FluentActions.Awaiting(() => lector.DocumentosAutorizadosAsync([_vigente.Id]))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*transacción*");
            }

            (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Should().NotBeEmpty("control: fuera de la transacción se lee");
        }

        (await AccesosEnElTenantPropietarioAsync()).Select(a => a.Tipo)
            .Should().Equal([TipoAccesoLecturaInbound.Listado], "solo la lectura de fuera de la transacción; las rechazadas no llegaron a la base");
    }

    // ---------- DN-7, opción (a), y D-1 (2026-11-14): la línea Inbound «a presupuesto» en el Producto Contratado ----------
    // La lectura entre Tenants exige que el Tenant del Cliente empresarial (X, Tenant beneficiario) tenga un Producto
    // Contratado de la línea Inbound vigente. Lo decide el TenantId de la fila, nunca el Pagador TALVEG. El fixture se lo da
    // a X, a Y y a Z (así los demás negativos fallan solo por su motivo): cada prueba de abajo se lo quita a X de una forma
    // y comprueba 0 filas en las tres funciones públicas, sin traza.
    // Mutación declarada: quitar el EXISTS de app_inbound_tenant_contratista_del_contrato deja estas pruebas en rojo.

    [Fact]
    public async Task Sin_linea_Inbound_vigente_en_el_Tenant_lector_las_tres_funciones_devuelven_0_filas()
    {
        await using (var control = Contexto(_lector.Id, _usuarioLector))
        {
            (await new LectorDocumentosInboundEnBase(control).AutorizacionDelContratoAsync(_vigente.Id))
                .Should().NotBeNull("control: con la línea Inbound vigente el mismo contrato sí responde");
        }

        await FinalizarLineaInboundDelLectorAsync();

        await ComprobarSinLecturaAsync(_lector.Id, _usuarioLector, "la línea Inbound de X está finalizada");
    }

    [Fact]
    public async Task Una_linea_Inbound_eliminada_o_solo_la_linea_Outbound_no_abren_la_lectura()
    {
        await using (var contexto = Contexto(_lector.Id))
        {
            var linea = await contexto.ProductosContratados.SingleAsync(p => p.Id == _lineaInbound);
            linea.MarcarComoEliminado(_usuarioLector);
            contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.OutboundGestionPropia, PagadorDelLector,
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        await ComprobarSinLecturaAsync(_lector.Id, _usuarioLector,
            "la línea Inbound está eliminada, aunque siga Vigente, y la Outbound vigente no es la línea Inbound");
    }

    [Fact]
    public async Task Una_linea_Inbound_vigente_con_inicio_futuro_no_abre_la_lectura()
    {
        // El dominio no deja contratar con inicio futuro (ProductoContratado.Contratar), y la política de INSERT de
        // cae_app_aprovisionamiento tampoco (issue #2259), pero el propietario de la base no pasa por ella: el gate sigue el
        // criterio de EstaVigenteEn como defensa y no da por vigente lo que aún no ha empezado.
        await FinalizarLineaInboundDelLectorAsync();
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var insertar = new NpgsqlCommand(
                """
                INSERT INTO "ProductosContratados" ("Id", "Linea", "PagadorStripeCustomerId", "Tramo", "Modalidad",
                    "VigenteDesdeUtc", "VigenteHastaUtc", "Estado", "TenantId", "Version", "CreadoEnUtc", "EstaEliminado")
                VALUES (@id, 'Inbound', 'cus_PagadorDelLector', 'De1A10', 'Anual', now() + interval '1 day', NULL, 'Vigente',
                    @tenant, @id, now(), false);
                """, conexion);
            insertar.Parameters.AddWithValue("id", Guid.NewGuid());
            insertar.Parameters.AddWithValue("tenant", _lector.Id);
            (await insertar.ExecuteNonQueryAsync()).Should().Be(1, "precondición: la fila existe, vigente y con inicio mañana");
        }

        await ComprobarSinLecturaAsync(_lector.Id, _usuarioLector, "la línea Inbound de X empieza mañana");
    }

    [Fact]
    public async Task La_linea_Inbound_de_otro_Tenant_o_del_mismo_Pagador_no_abre_la_lectura_del_Tenant_lector()
    {
        await FinalizarLineaInboundDelLectorAsync();
        foreach (var tenant in new[] { _contratista.Id, _otroLector.Id })
        {
            await using var contexto = Contexto(tenant);
            (await contexto.ProductosContratados.CountAsync(p => p.Linea == LineaProductoContratado.Inbound
                    && p.Estado == EstadoProductoContratado.Vigente && p.PagadorStripeCustomerId == PagadorDelLector))
                .Should().Be(1, "precondición: el fixture da a Y y a Z su línea Inbound vigente, con el Pagador TALVEG de X");
        }

        await ComprobarSinLecturaAsync(_lector.Id, _usuarioLector,
            "Y y Z tienen la línea Inbound vigente, pagada por el mismo Pagador TALVEG que X, pero el gate mira el Tenant beneficiario lector");
    }

    [Fact]
    public async Task La_migracion_de_la_linea_Inbound_solo_anade_el_gate_y_su_Down_no_reabre_la_lectura()
    {
        // Como las de fallo cerrado y Empresa propia única: el SQL de la migración sobre el catálogo ya migrado, en una
        // transacción. Los CHECK de la columna los cubren ProductosContratadosBajoRuntimeTests y el modelo de EF.
        // El Down no restaura la versión de AnadeLecturaInboundEntreTenants: eso reabriría la lectura entre Tenants a un
        // Tenant sin línea Inbound. Deja la auxiliar denegando siempre, también con contrato, autorización y línea vigentes.
        // Mutación declarada: quitar el AND false del Down deja esta prueba en rojo.
        var migracion = new AnadeLineaInboundProductoContratado();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        // La auxiliar vigente ya no es la de esta migración: AnadeEstadoContratoAcceso (B-05) le añadió el filtro de estado,
        // y su propia prueba comprueba que solo añade eso. Aquí se compara el cuerpo que deja el Up de B-01.
        (await EvaluarTenantContratistaAsync(conexion, transaccion)).Should().Be(_contratista.Id,
            "control: con la migración aplicada, el contrato vigente del fixture, con la línea Inbound de X, responde");

        await EjecutarAsync(conexion, transaccion, migracion.DownOperations.OfType<SqlOperation>().Single().Sql);
        var revertida = await TenantContratistaDelContratoAsync(conexion, transaccion);
        (await EvaluarTenantContratistaAsync(conexion, transaccion)).Should().BeNull(
            "tras el Down la auxiliar deniega siempre: revertir no reabre la lectura entre Tenants");

        await EjecutarAsync(conexion, transaccion, migracion.UpOperations.OfType<SqlOperation>().Single().Sql);
        var vigente = await TenantContratistaDelContratoAsync(conexion, transaccion);
        (await EvaluarTenantContratistaAsync(conexion, transaccion)).Should().Be(_contratista.Id, "el Up vuelve a abrirla con la línea");

        revertida.PropietarioYPermisos.Should().Be(vigente.PropietarioYPermisos, "CREATE OR REPLACE conserva propietario y privilegios");
        GateLineaInbound.Matches(vigente.Definicion).Should().HaveCount(1, "la función exige la línea Inbound vigente del Tenant lector");
        DenegacionTotal.Matches(revertida.Definicion).Should().HaveCount(1, "el Down deniega del todo");
        revertida.Definicion.Should().NotContain("ProductosContratados",
            "el cuerpo denegador no depende de la tabla, que el Down de AnadeProductosContratados puede borrar después");
        GateLineaInbound.Replace(vigente.Definicion, "").Should().Be(DenegacionTotal.Replace(revertida.Definicion, ""),
            "fuera del gate y de la denegación, el cuerpo, la firma, el lenguaje, la volatilidad y el search_path son los mismos");

        await transaccion.RollbackAsync();
    }

    [Fact]
    public async Task La_migracion_de_estado_del_contrato_solo_anade_el_filtro_de_estado_y_su_Down_solo_lo_quita()
    {
        // B-05: como las anteriores, el SQL de la migración sobre el catálogo ya migrado, en una transacción.
        var migracion = new AnadeEstadoContratoAcceso();
        static string DeLaAuxiliar(IEnumerable<MigrationOperation> operaciones) => operaciones.OfType<SqlOperation>()
            .Single(o => o.Sql.Contains("app_inbound_tenant_contratista_del_contrato", StringComparison.Ordinal)).Sql;
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        // La auxiliar vigente ya no es la de esta migración: GateInboundConRelojDeEvaluacion le cambió el reloj del gate, y
        // su propia prueba comprueba que solo cambia eso. Aquí se parte del cuerpo que deja el Up de B-05.
        await EjecutarAsync(conexion, transaccion, DeLaAuxiliar(migracion.UpOperations));
        var vigente = await TenantContratistaDelContratoAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, DeLaAuxiliar(migracion.DownOperations));
        var anterior = await TenantContratistaDelContratoAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, DeLaAuxiliar(migracion.UpOperations));

        (await TenantContratistaDelContratoAsync(conexion, transaccion)).Should().Be(vigente, "el Up deja la función como la deja la migración");
        anterior.PropietarioYPermisos.Should().Be(vigente.PropietarioYPermisos, "CREATE OR REPLACE conserva propietario y privilegios");
        FiltroEstadoContrato.Matches(vigente.Definicion).Should().HaveCount(1, "solo Activo y Finalizado dan acceso");
        GateLineaInbound.Matches(anterior.Definicion).Should().HaveCount(1, "el Down vuelve a la versión de B-01, con el gate");
        FiltroEstadoContrato.Replace(vigente.Definicion, "").Should().Be(anterior.Definicion,
            "fuera del filtro de estado, el cuerpo, la firma, el lenguaje, la volatilidad y el search_path son los mismos");

        await transaccion.RollbackAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_transaccion_lectora_anterior_a_la_correccion_ve_la_corregida_y_tras_una_baja_ninguna(bool corregir)
    {
        // Issue #2257 y hallazgo 1 de Codex, ronda 3, en la #2256: la función real del gate, no una copia de su predicado.
        // La lectora (READ COMMITTED) fija su now() antes de que empiece la escritora y consulta después de su COMMIT. La
        // escritora hace lo que CorregirLineaInboundCommand y DarDeBajaLineaInboundCommand: fin de la vigente y, al
        // corregir, inicio de la nueva en el now() de su propia transacción. Con el now() de la lectora en el gate, la
        // corregida no contaría (su inicio es posterior) y esta prueba fallaría.
        await using var lectora = new NpgsqlConnection(_cadena);
        await lectora.OpenAsync();
        await using var lectura = await lectora.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        await using (var fijar = new NpgsqlCommand("SELECT now(); SELECT pg_sleep(0.05);", lectora, lectura))
            await fijar.ExecuteNonQueryAsync();
        (await EvaluarTenantContratistaAsync(lectora, lectura)).Should().Be(_contratista.Id, "control: antes, la línea vigente cuenta");

        await CorregirODarDeBajaConfirmadoAsync(corregir);

        await using (var vigentes = new NpgsqlCommand(
                         $"""
                         SELECT count(*) FROM public."ProductosContratados"
                          WHERE "TenantId" = '{_lector.Id}' AND "Linea" = 'Inbound' AND "Estado" = 'Vigente' AND NOT "EstaEliminado"
                            AND "VigenteDesdeUtc" > now();
                         """, lectora, lectura))
            ((long)(await vigentes.ExecuteScalarAsync())!).Should().Be(corregir ? 1 : 0,
                "control: la lectora ve confirmada la corregida, con un inicio posterior a su now()");
        (await EvaluarTenantContratistaAsync(lectora, lectura)).Should().Be(corregir ? _contratista.Id : null,
            corregir
                ? "sin hueco: la lectora anterior ve exactamente una línea vigente, la corregida"
                : "tras la baja confirmada, ninguna línea vigente cuenta");

        await lectura.RollbackAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_lectura_publica_cuya_consulta_interna_se_evalua_tras_la_correccion_sigue_autorizada_y_tras_una_baja_no(bool corregir)
    {
        await CompatibilidadLecturaAnterior.RestaurarAsync(_cadena);
        // Hallazgo 1 de Codex, ronda 4, en la #2256: la función pública real, bajo cae_app_runtime con contexto firmado.
        // Una sentencia exterior (el DO) empieza, se retiene en un candado consultivo, y mientras tanto la escritora corrige
        // o da de baja y confirma. Solo entonces la consulta interna llama a app_inbound_documentos_autorizados, que es
        // PL/pgSQL VOLATILE: su instantánea ve el COMMIT, pero statement_timestamp() sigue siendo el inicio del DO, anterior
        // al inicio de la corregida. Con statement_timestamp() (o now()) en el gate, la corrección dejaría la lectura vacía.
        // Sin tiempos: la escritora solo empieza cuando la lectora ya espera el candado (pg_locks).
        var clave = Random.Shared.NextInt64(1, long.MaxValue);
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await contexto.Database.OpenConnectionAsync();
        var lectora = (NpgsqlConnection)contexto.Database.GetDbConnection();
        var documentosAntes = await DocumentosAutorizadosEnSesionAsync(lectora);
        documentosAntes.Should().BePositive("control: antes, el contrato vigente con la línea Inbound da lectura");
        int pidLectora;
        await using (var pid = new NpgsqlCommand("SELECT pg_backend_pid()", lectora))
            pidLectora = (int)(await pid.ExecuteScalarAsync())!;

        await using var bloqueo = new NpgsqlConnection(_cadena);
        await bloqueo.OpenAsync();
        await EjecutarSinTransaccionAsync(bloqueo, $"SELECT pg_advisory_lock({clave})");

        var lectura = Task.CompletedTask;
        Guid? nueva;
        try
        {
            lectura = EjecutarSinTransaccionAsync(lectora,
                $"""
                DO $$
                BEGIN
                  PERFORM pg_catalog.pg_advisory_lock({clave});
                  PERFORM pg_catalog.set_config('prueba.inicio_sentencia', pg_catalog.statement_timestamp()::text, false);
                  PERFORM pg_catalog.set_config('prueba.documentos',
                      (SELECT count(*)::text FROM public.app_inbound_documentos_autorizados('{_vigente.Id}'::uuid)), false);
                  PERFORM pg_catalog.pg_advisory_unlock({clave});
                END
                $$;
                """);
            await EsperarAQueEspereElCandadoAsync(bloqueo, pidLectora, lectura);

            nueva = await CorregirODarDeBajaConfirmadoAsync(corregir);
        }
        finally
        {
            // Siempre: un fallo a medias no deja el DO de la lectora colgado ni la conexión de vuelta al pool con el
            // candado de sesión tomado. Aquí solo se espera a la lectora, sin propagar su error, para no tapar el original.
            await EjecutarSinTransaccionAsync(bloqueo, $"SELECT pg_advisory_unlock({clave})");
            await Task.WhenAny(lectura, Task.Delay(TimeSpan.FromSeconds(30)));
        }
        await lectura.WaitAsync(TimeSpan.FromSeconds(1));

        if (nueva is { } id)
            (await EmpiezaDespuesDeAsync(id, await LeerAjusteAsync(lectora, "prueba.inicio_sentencia"))).Should().BeTrue(
                "control: la corregida empieza después del statement_timestamp() de la sentencia exterior");
        long.Parse(await LeerAjusteAsync(lectora, "prueba.documentos"), System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(corregir ? documentosAntes : 0,
                corregir
                    ? "sin hueco: la consulta interna que ve la corrección confirmada cuenta la corregida"
                    : "tras la baja confirmada, ninguna línea vigente da lectura");
    }

    [Fact]
    public async Task Una_instantanea_que_aun_no_ve_la_correccion_sigue_viendo_la_sustituida_vigente_y_no_la_nueva()
    {
        // Caso inverso (contrato de la coordinadora, ronda 5): clock_timestamp() no concede nada que la instantánea no vea.
        // La lectora en REPEATABLE READ fija su instantánea antes de la corrección; tras el COMMIT, la hora ya pasó el inicio
        // de la corregida, pero para esa instantánea la corrección no existe. Cuenta la sustituida porque la ve Vigente, y
        // no la nueva porque no está confirmada para ella: la razón es la visibilidad, no la hora.
        await using var lectora = new NpgsqlConnection(_cadena);
        await lectora.OpenAsync();
        await using var lectura = await lectora.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        (await EvaluarTenantContratistaAsync(lectora, lectura)).Should().Be(_contratista.Id, "control: la instantánea queda fijada aquí");

        var nueva = await CorregirODarDeBajaConfirmadoAsync(corregir: true);

        (await LineasInboundVigentesAsync(lectora, lectura)).Should().Equal(new[] { _lineaInbound },
            "la instantánea anterior ve la sustituida Vigente y no ve la corregida");
        (await EvaluarTenantContratistaAsync(lectora, lectura)).Should().Be(_contratista.Id,
            "cuenta la sustituida, que para esta instantánea sigue vigente");
        await lectura.RollbackAsync();

        await using var despues = new NpgsqlConnection(_cadena);
        await despues.OpenAsync();
        await using var nuevaLectura = await despues.BeginTransactionAsync();
        (await LineasInboundVigentesAsync(despues, nuevaLectura)).Should().Equal(new[] { nueva!.Value },
            "control: una instantánea posterior al COMMIT solo ve la corregida");
        await nuevaLectura.RollbackAsync();
    }

    /// <summary>
    /// Lo que hacen <c>CorregirLineaInboundCommand</c> y <c>DarDeBajaLineaInboundCommand</c>, en una transacción propia
    /// confirmada: fin de la línea vigente del lector y, al corregir, la nueva con el inicio en el <c>now()</c> de esa
    /// transacción. Devuelve el Id de la nueva, o null tras una baja.
    /// </summary>
    private async Task<Guid?> CorregirODarDeBajaConfirmadoAsync(bool corregir)
    {
        Guid? nueva = corregir ? Guid.NewGuid() : null;
        await using var escritora = new NpgsqlConnection(_cadena);
        await escritora.OpenAsync();
        await using var escritura = await escritora.BeginTransactionAsync();
        await EjecutarAsync(escritora, escritura,
            $"""UPDATE public."ProductosContratados" SET "Estado" = 'Finalizado', "VigenteHastaUtc" = now() WHERE "Id" = '{_lineaInbound}';""");
        if (nueva is { } id)
            await EjecutarAsync(escritora, escritura,
                $"""
                INSERT INTO public."ProductosContratados" ("Id", "Linea", "PagadorStripeCustomerId", "Tramo", "Modalidad",
                    "VigenteDesdeUtc", "VigenteHastaUtc", "Estado", "TenantId", "Version", "CreadoEnUtc", "EstaEliminado")
                VALUES ('{id}', 'Inbound', '{PagadorDelLector}', 'De11A40', 'Anual', now(), NULL, 'Vigente',
                    '{_lector.Id}', '{Guid.NewGuid()}', now(), false);
                """);
        await escritura.CommitAsync();
        return nueva;
    }

    private async Task<List<Guid>> LineasInboundVigentesAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion)
    {
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT "Id" FROM public."ProductosContratados"
             WHERE "TenantId" = '{_lector.Id}' AND "Linea" = 'Inbound' AND "Estado" = 'Vigente' AND NOT "EstaEliminado"
            """, conexion, transaccion);
        var ids = new List<Guid>();
        await using var filas = await comando.ExecuteReaderAsync();
        while (await filas.ReadAsync())
            ids.Add(filas.GetGuid(0));
        return ids;
    }

    private async Task<bool> EmpiezaDespuesDeAsync(Guid producto, string instante)
    {
        // La comparación la hace la base, con los dos instantes en timestamptz: sin conversiones de texto en .NET.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT "VigenteDesdeUtc" > @instante::timestamptz FROM public."ProductosContratados" WHERE "Id" = @producto""", conexion);
        comando.Parameters.AddWithValue("instante", instante);
        comando.Parameters.AddWithValue("producto", producto);
        return (bool)(await comando.ExecuteScalarAsync())!;
    }

    private async Task<long> DocumentosAutorizadosEnSesionAsync(NpgsqlConnection conexion)
    {
        await using var comando = new NpgsqlCommand(
            $"SELECT count(*) FROM public.app_inbound_documentos_autorizados('{_vigente.Id}'::uuid)", conexion);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private static async Task EjecutarSinTransaccionAsync(NpgsqlConnection conexion, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    private static async Task<string> LeerAjusteAsync(NpgsqlConnection conexion, string nombre)
    {
        await using var comando = new NpgsqlCommand($"SELECT current_setting('{nombre}')", conexion);
        return (string)(await comando.ExecuteScalarAsync())!;
    }

    private static async Task EsperarAQueEspereElCandadoAsync(NpgsqlConnection observadora, int pid, Task lectura)
    {
        // Sondeo del catálogo, no un tiempo fijo: termina en cuanto la lectora espera el candado consultivo.
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (lectura.IsCompleted)
            {
                await lectura; // propaga el error de la lectora, si lo hubo
                throw new InvalidOperationException("La lectora terminó sin quedar retenida en el candado consultivo.");
            }
            await using (var espera = new NpgsqlCommand(
                             $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND pid = {pid}", observadora))
                if ((long)(await espera.ExecuteScalarAsync())! == 1)
                    return;
            DateTime.UtcNow.Should().BeBefore(limite, "la lectora no llegó a esperar el candado");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task La_migracion_del_reloj_de_evaluacion_solo_cambia_el_reloj_del_gate_y_su_Down_lo_restaura()
    {
        // Opción B del 2026-11-15 (hallazgo 1 de Codex, rondas 3 y 4, en la #2256): el gate compara con clock_timestamp().
        var migracion = new GateInboundConRelojDeEvaluacion();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        // La auxiliar vigente ya no es la de esta migración: LecturaInboundPorParticipacion (IN-44, parte 2b3) le cambió de
        // dónde sale el Tenant TEC, y su propia prueba comprueba que solo cambia eso. Aquí se parte del cuerpo que deja este Up.
        await EjecutarAsync(conexion, transaccion, migracion.UpOperations.OfType<SqlOperation>().Single().Sql);
        var vigente = await TenantContratistaDelContratoAsync(conexion, transaccion);
        (await EvaluarTenantContratistaAsync(conexion, transaccion)).Should().Be(_contratista.Id,
            "control: con la migración aplicada, el contrato vigente del fixture, con la línea Inbound de X, responde");
        await EjecutarAsync(conexion, transaccion, migracion.DownOperations.OfType<SqlOperation>().Single().Sql);
        var anterior = await TenantContratistaDelContratoAsync(conexion, transaccion);
        await EjecutarAsync(conexion, transaccion, migracion.UpOperations.OfType<SqlOperation>().Single().Sql);

        (await TenantContratistaDelContratoAsync(conexion, transaccion)).Should().Be(vigente, "el Up deja la función como la deja la migración");
        anterior.PropietarioYPermisos.Should().Be(vigente.PropietarioYPermisos, "CREATE OR REPLACE conserva propietario y privilegios");
        GateLineaInbound.Matches(anterior.Definicion).Should().HaveCount(1, "el Down vuelve al gate con el now() de B-05");
        GateLineaInbound.Matches(vigente.Definicion).Should().BeEmpty("el gate vigente ya no compara con now()");
        vigente.Definicion.Should().Contain("""pc."VigenteDesdeUtc" <= pg_catalog.clock_timestamp());""");
        vigente.Definicion.Should().Contain(" STABLE", "la función del gate sigue siendo STABLE: usa la instantánea de quien la llama");
        vigente.Definicion.Replace("pg_catalog.clock_timestamp()", "pg_catalog.now()").Should().Be(anterior.Definicion,
            "fuera del reloj del gate, el cuerpo, la firma, el lenguaje, la volatilidad y el search_path son los mismos");

        await transaccion.RollbackAsync();
    }

    [Fact]
    public async Task La_migracion_por_participacion_solo_cambia_de_donde_sale_el_Tenant_TEC_y_su_Down_lo_restaura()
    {
        // IN-44, parte 2b3: el SQL de la migración sobre el catálogo ya migrado, en una transacción. Las cinco funciones.
        var migracion = new LecturaInboundPorParticipacion();
        string[] firmas =
        [
            "public.app_inbound_tenant_contratista_del_contrato(uuid,uuid,date)", "public.app_inbound_tec_requerimientos()",
            "public.app_inbound_tec_veredictos()", "public.app_inbound_tec_credenciales()", "public.app_inbound_tec_ingresos(date,date)",
        ];
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        async Task<List<FuncionInbound>> Catalogo()
        {
            var funciones = new List<FuncionInbound>();
            foreach (var firma in firmas)
            {
                await using var comando = new NpgsqlCommand(
                    """
                    SELECT pg_get_functiondef(oid), pg_get_userbyid(proowner) || ' ' || COALESCE(proacl::text, '')
                    FROM pg_proc WHERE oid = @firma::regprocedure
                    """, conexion, transaccion);
                comando.Parameters.AddWithValue("firma", firma);
                await using var fila = await comando.ExecuteReaderAsync();
                (await fila.ReadAsync()).Should().BeTrue(firma);
                funciones.Add(new FuncionInbound(fila.GetString(0), fila.GetString(1)));
            }

            return funciones;
        }

        // AlineaLecturaRequerimientosTecConCapas (B-15b) y LecturaRequerimientosTecConInclusionesYEquivalencias (segundo corte de
        // X-2) redefinen después app_inbound_tec_requerimientos() con más columnas, y CREATE OR REPLACE no cambia el tipo de
        // retorno: se parte de lo que deja esta migración, que es lo que restaura el Down de B-15b (borra la función, sea cual sea
        // la definición vigente, y la vuelve a crear). Antes, EndureceFuncionesDefinerInbound, más reciente todavía, vuelve a
        // dejar las credenciales y los ingresos con el texto de esta migración (sin el filtro del Trabajador vivo) y devuelve
        // EXECUTE a los veredictos: se compara con lo que deja esta migración, no con lo que dejan las posteriores.
        // LecturaVeredictosTecPorAsignacion cambia el tipo de retorno de los veredictos: su Down va primero.
        // AcotaLecturasYReferenciaInbound, posterior, solo añade el tope de 92 días a los ingresos con CREATE OR REPLACE; el
        // Down de EndureceFuncionesDefinerInbound sobrescribe el cuerpo entero, así que no hace falta deshacerla antes.
        foreach (var operacion in new LecturaVeredictosTecPorAsignacion().DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        foreach (var operacion in new AnadeAsignacionConfirmadaParaTce().DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        foreach (var operacion in new EndureceFuncionesDefinerInbound().DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        foreach (var operacion in new AlineaLecturaRequerimientosTecConCapas().DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);

        var vigentes = await Catalogo();
        foreach (var operacion in migracion.DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        var anteriores = await Catalogo();
        (await EvaluarTenantContratistaAsync(conexion, transaccion)).Should().Be(_contratista.Id,
            "control: la auxiliar anterior responde por la columna del contrato");
        foreach (var operacion in migracion.UpOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);

        (await Catalogo()).Should().Equal(vigentes, "el Up deja las cinco funciones como las deja la migración");
        for (var i = 0; i < firmas.Length; i++)
        {
            anteriores[i].PropietarioYPermisos.Should().Be(vigentes[i].PropietarioYPermisos,
                $"CREATE OR REPLACE conserva propietario y privilegios de {firmas[i]}");
            vigentes[i].Definicion.Should().Contain("\"ParticipacionesContratoAcceso\" pa", firmas[i]);
            anteriores[i].Definicion.Should().NotContain("ParticipacionesContratoAcceso", firmas[i]);
        }

        foreach (var (vigente, anterior) in vigentes.Zip(anteriores).Skip(1))
        {
            vigente.Definicion.Should().NotContain(LecturaInboundPorParticipacion.FiltroPorContrato);
            vigente.Definicion.Replace(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec, LecturaInboundPorParticipacion.FiltroPorContrato)
                .Should().Be(anterior.Definicion, "fuera del filtro del Tenant TEC, la lectura inversa es la misma");
        }

        await transaccion.RollbackAsync();
    }

    [Fact]
    public async Task La_auxiliar_resuelve_el_Tenant_TEC_por_la_participacion_vigente_y_con_dos_Tenants_TEC_no_elige()
    {
        // IN-44, parte 2b3 (D3). Con la identidad propietaria y en una transacción que se deshace. El contrato no cambia en
        // toda la prueba: Activo, en fechas, con la línea Inbound y con su columna "TenantContratistaId" en el Tenant TEC.
        var otroTec = Guid.NewGuid();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        // El disparador solo permite anular si el alta es posterior al día de Madrid de esta transacción.
        await using var reloj = new NpgsqlCommand("SELECT pg_catalog.now()", conexion, transaccion);
        var hoy = DiaDeNegocio.De((DateTime)(await reloj.ExecuteScalarAsync())!);
        var manana = hoy.AddDays(1);

        async Task Participaciones(string sql, int filas = 1)
        {
            await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
            var valores = new Dictionary<string, object>
            {
                ["contrato"] = _vigente.Id,
                ["hoy"] = hoy,
                ["manana"] = manana,
                ["inicio"] = _vigente.FechaInicio,
                ["otroTec"] = otroTec,
                ["usuario"] = _usuarioLector,
            };
            foreach (var (nombre, valor) in valores.Where(v => sql.Contains("@" + v.Key, StringComparison.Ordinal)))
                comando.Parameters.AddWithValue(nombre, valor);
            (await comando.ExecuteNonQueryAsync()).Should().Be(filas, sql);
        }

        (await EvaluarTenantContratistaAsync(conexion, transaccion, hoy)).Should().Be(_contratista.Id, "control: la participación del alta, Activa y empezada");

        await Participaciones("""UPDATE public."ParticipacionesContratoAcceso" SET "FechaAlta" = @manana WHERE "ContratoAccesoId" = @contrato""");
        (await EvaluarTenantContratistaAsync(conexion, transaccion, hoy)).Should().BeNull("una participación que aún no ha empezado no da lectura");
        (await EvaluarTenantContratistaAsync(conexion, transaccion, manana)).Should().Be(_contratista.Id, "el día de su alta ya cuenta");

        await Participaciones(
            """
            UPDATE public."ParticipacionesContratoAcceso"
               SET "FechaAlta" = @inicio, "Estado" = 'Retirada', "FechaRetirada" = @manana,
                   "RetiradaPorUsuarioId" = @usuario, "RetiradaEnUtc" = now()
             WHERE "ContratoAccesoId" = @contrato
            """);
        (await EvaluarTenantContratistaAsync(conexion, transaccion, hoy)).Should().Be(_contratista.Id, "una Retirada cuenta hasta la víspera de su retirada");
        (await EvaluarTenantContratistaAsync(conexion, transaccion, manana)).Should().BeNull("el día de su retirada ya no da lectura (D3)");

        // Otra participación vigente con otro Tenant TEC. La base no lo admite hoy (el disparador de la parte 2b1 solo deja
        // el Tenant TEC del contrato), así que el disparador se apaga dentro de la transacción para llegar al estado.
        await Participaciones("""ALTER TABLE public."ParticipacionesContratoAcceso" DISABLE TRIGGER "TR_ParticipacionesContratoAcceso_TenantContratista";""", -1);
        await Participaciones(
            """
            INSERT INTO public."ParticipacionesContratoAcceso"
                ("Id", "ContratoAccesoId", "ClienteEmpresarialId", "EmpresaContratistaId", "Estado", "FechaAlta", "TenantId",
                 "Version", "CreadoEnUtc", "EstaEliminado", "TenantContratistaId")
            SELECT gen_random_uuid(), "ContratoAccesoId", "ClienteEmpresarialId", "EmpresaContratistaId", 'Activa', @hoy, "TenantId",
                   gen_random_uuid(), now(), false, @otroTec
              FROM public."ParticipacionesContratoAcceso" WHERE "ContratoAccesoId" = @contrato
            """);
        await Participaciones("""ALTER TABLE public."ParticipacionesContratoAcceso" ENABLE TRIGGER "TR_ParticipacionesContratoAcceso_TenantContratista";""", -1);
        (await EvaluarTenantContratistaAsync(conexion, transaccion, hoy)).Should().BeNull(
            "con participaciones vigentes de dos Tenants TEC la auxiliar no elige: la lectura del Tenant TCE se cierra");
        (await EvaluarTenantContratistaAsync(conexion, transaccion, manana)).Should().Be(otroTec,
            "cuando solo queda una vigente, el Tenant TEC es el de esa participación y no el de la columna del contrato");

        await Participaciones(
            """UPDATE public."ParticipacionesContratoAcceso" SET "EstaEliminado" = true WHERE "ContratoAccesoId" = @contrato AND "Estado" = 'Activa'""");
        (await EvaluarTenantContratistaAsync(conexion, transaccion, manana)).Should().BeNull("una participación eliminada no da lectura");
        (await EvaluarTenantContratistaAsync(conexion, transaccion, hoy)).Should().Be(_contratista.Id, "y deja de contar como segundo Tenant TEC");

        // Una Anulada cuyo día de alta ya llegó: la deja fuera su estado, no su fecha. Se anula con el alta en mañana (la
        // base solo deja anular antes del alta) y se lee el día de mañana.
        await Participaciones(
            """
            INSERT INTO public."ParticipacionesContratoAcceso"
                ("Id", "ContratoAccesoId", "ClienteEmpresarialId", "EmpresaContratistaId", "Estado", "FechaAlta", "TenantId",
                 "Version", "CreadoEnUtc", "EstaEliminado")
            SELECT gen_random_uuid(), "ContratoAccesoId", "ClienteEmpresarialId", "EmpresaContratistaId", 'Activa', @manana, "TenantId",
                   gen_random_uuid(), now(), false
              FROM public."ParticipacionesContratoAcceso" WHERE "ContratoAccesoId" = @contrato AND "Estado" = 'Retirada'
            """);
        (await EvaluarTenantContratistaAsync(conexion, transaccion, manana)).Should().Be(_contratista.Id,
            "control: la participación nueva, Activa desde mañana y con el Tenant TEC del contrato, da lectura mañana");
        await Participaciones(
            """
            UPDATE public."ParticipacionesContratoAcceso"
               SET "Estado" = 'Anulada', "RetiradaPorUsuarioId" = @usuario, "RetiradaEnUtc" = now()
             WHERE "ContratoAccesoId" = @contrato AND "Estado" = 'Activa' AND NOT "EstaEliminado"
            """);
        (await EvaluarTenantContratistaAsync(conexion, transaccion, manana)).Should().BeNull("una Anulada nunca da lectura, tampoco llegado su día de alta");

        await transaccion.RollbackAsync();
    }

    [Theory]
    [InlineData("Activo", null, true)]
    [InlineData("Activo", 0, true)]          // cerrado hoy por la ranura anterior, que no toca la columna Estado
    [InlineData("Finalizado", 0, true)]
    [InlineData("Finalizado", 10, true)]
    [InlineData("PendienteDeConfirmar", null, false)]
    [InlineData("Suspendido", null, false)]
    [InlineData("Suspendido", 0, false)]     // un cierre real de hoy o futuro no le devuelve el acceso a un Suspendido
    [InlineData("Suspendido", 10, false)]
    [InlineData("Cancelado", null, false)]
    [InlineData("Cancelado", 10, false)]
    [InlineData("Rechazado", null, false)]
    public async Task Solo_un_contrato_Activo_o_Finalizado_da_lectura_entre_Tenants(string estado, int? diasHastaElCierre, bool daLectura)
    {
        // Con la identidad propietaria y en una transacción: el mismo contrato vigente en fechas, vinculado y con la línea
        // Inbound de X, en cada estado, sin cierre real o con uno de hoy o futuro (Finalizado lo exige:
        // CK_ContratosAcceso_FinalizadoConCierre).
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await FijarEstadoYCierreAsync(conexion, transaccion, _vigente.Id, estado,
            diasHastaElCierre is { } dias ? _hoy.AddDays(dias) : null);

        (await EvaluarTenantContratistaAsync(conexion, transaccion)).Should().Be(daLectura ? _contratista.Id : null,
            $"{estado} con cierre {diasHastaElCierre?.ToString() ?? "ninguno"}");

        await transaccion.RollbackAsync();
    }

    [Theory]
    [InlineData("Activo", -10, null, true)]
    [InlineData("Activo", 0, null, true)]
    [InlineData("Finalizado", -10, 0, true)]
    [InlineData("Suspendido", -10, null, false)]
    [InlineData("Suspendido", -10, 10, false)]        // cierre futuro que escribió la ranura anterior
    [InlineData("Suspendido", 0, null, false)]        // empieza hoy: el cierre en el inicio aún daría hoy
    [InlineData("Suspendido", -1, null, false)]       // empezó ayer
    [InlineData("Suspendido", -400, null, false)]     // antiguo: también eliminado, sin margen de fechas
    [InlineData("Cancelado", -400, 10, false)]
    [InlineData("PendienteDeConfirmar", -10, null, false)]
    [InlineData("PendienteDeConfirmar", 0, null, false)]
    [InlineData("Cancelado", -10, null, false)]
    [InlineData("Cancelado", 0, 10, false)]
    [InlineData("Rechazado", -10, null, false)]
    [InlineData("Rechazado", 0, null, false)]
    public async Task El_Down_de_la_migracion_de_estado_no_devuelve_la_lectura_a_un_contrato_que_no_daba_acceso(
        string estado, int diasDesdeElInicio, int? diasHastaElCierre, bool daLectura)
    {
        // El Down entero sobre el catálogo ya migrado, en una transacción: sus SQL en orden (disparador, relleno que falla
        // cerrado, auxiliar de B-01). Sin el relleno, la auxiliar de B-01 decide solo por fechas y todos los casos de abajo
        // darían lectura. Activo y Finalizado son el control: el Down no les quita lo que ya daban.
        // Mutación declarada: quitar el relleno, quitar la marca de eliminado o volver a acotarla por fecha de inicio deja
        // esta prueba en rojo (los casos de hoy, de ayer y antiguos se leen también en el día de su inicio).
        var migracion = new AnadeEstadoContratoAcceso();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await using (var inicio = new NpgsqlCommand(
                         """UPDATE public."ContratosAcceso" SET "FechaInicio" = @inicio WHERE "Id" = @contrato""", conexion, transaccion))
        {
            inicio.Parameters.AddWithValue("inicio", _hoy.AddDays(diasDesdeElInicio));
            inicio.Parameters.AddWithValue("contrato", _vigente.Id);
            (await inicio.ExecuteNonQueryAsync()).Should().Be(1);
        }
        await FijarEstadoYCierreAsync(conexion, transaccion, _vigente.Id, estado,
            diasHastaElCierre is { } dias ? _hoy.AddDays(dias) : null);

        (await EvaluarTenantContratistaAsync(conexion, transaccion)).Should().Be(daLectura ? _contratista.Id : null,
            "control: con la migración aplicada, solo Activo y Finalizado dan lectura");

        var sqlDelDown = migracion.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).ToList();
        sqlDelDown.Should().HaveCount(3, "disparador, relleno y auxiliar, en ese orden");
        foreach (var sql in sqlDelDown)
            await EjecutarAsync(conexion, transaccion, sql);

        (await EvaluarTenantContratistaAsync(conexion, transaccion)).Should().Be(daLectura ? _contratista.Id : null,
            $"tras el Down, la auxiliar de B-01 no da lectura a un {estado} que no la daba");
        // El peor día de negocio para quien lea: el del inicio, que el cierre en el inicio aún cubriría (cierre inclusivo).
        // Es el caso de una transacción o una petición cuyo día de negocio quedó atrás: sin margen de fechas, la marca de
        // eliminado lo cierra sea cual sea el día.
        (await EvaluarTenantContratistaAsync(conexion, transaccion, _hoy.AddDays(diasDesdeElInicio))).Should().Be(
            daLectura ? _contratista.Id : null, $"tras el Down, tampoco el día de su inicio da lectura un {estado}");

        // Qué hizo el relleno: a todo lo que no es Activo ni Finalizado, sea cual sea su fecha, el cierre en el inicio y la
        // marca de eliminado. Activo y Finalizado, intactos.
        var sinAcceso = estado is not ("Activo" or "Finalizado");
        await using (var leer = new NpgsqlCommand(
                         """SELECT "FechaCierreReal", "EstaEliminado" FROM public."ContratosAcceso" WHERE "Id" = @contrato""",
                         conexion, transaccion))
        {
            leer.Parameters.AddWithValue("contrato", _vigente.Id);
            await using var fila = await leer.ExecuteReaderAsync();
            (await fila.ReadAsync()).Should().BeTrue();
            DateOnly? cierre = fila.IsDBNull(0) ? null : fila.GetFieldValue<DateOnly>(0);
            DateOnly? cierreEsperado = sinAcceso ? _hoy.AddDays(diasDesdeElInicio)
                : diasHastaElCierre is { } d ? _hoy.AddDays(d) : null;
            cierre.Should().Be(cierreEsperado);
            fila.GetBoolean(1).Should().Be(sinAcceso, "el Down marca como eliminado todo lo que no es Activo ni Finalizado");
        }

        await transaccion.RollbackAsync();
    }

    private static async Task FijarEstadoYCierreAsync(
        NpgsqlConnection conexion, NpgsqlTransaction transaccion, Guid contrato, string estado, DateOnly? cierre)
    {
        await using var cambiar = new NpgsqlCommand(
            """
            UPDATE public."ContratosAcceso" SET "Estado" = @estado, "FechaCierreReal" = @cierre WHERE "Id" = @contrato
            """, conexion, transaccion);
        cambiar.Parameters.AddWithValue("estado", estado);
        cambiar.Parameters.Add(new NpgsqlParameter("cierre", NpgsqlTypes.NpgsqlDbType.Date) { Value = cierre is { } c ? (object)c : DBNull.Value });
        cambiar.Parameters.AddWithValue("contrato", contrato);
        (await cambiar.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static readonly Regex FiltroEstadoContrato = new(
        @"\s+AND c\.""Estado"" IN \('Activo', 'Finalizado'\)", RegexOptions.CultureInvariant);

    private static readonly Regex GateLineaInbound = new(
        @"\s+AND EXISTS \(SELECT 1 FROM public\.""ProductosContratados"" pc\s+WHERE pc\.""TenantId"" = p_lector AND pc\.""Linea"" = 'Inbound'\s+AND pc\.""Estado"" = 'Vigente' AND NOT pc\.""EstaEliminado""\s+AND pc\.""VigenteDesdeUtc"" <= pg_catalog\.now\(\)\)",
        RegexOptions.CultureInvariant);

    private static readonly Regex DenegacionTotal = new(@"\s+AND false(?=;)", RegexOptions.CultureInvariant);

    private async Task<Guid?> EvaluarTenantContratistaAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion, DateOnly? hoy = null)
    {
        await using var comando = new NpgsqlCommand(
            "SELECT public.app_inbound_tenant_contratista_del_contrato(@lector, @contrato, @hoy)", conexion, transaccion);
        comando.Parameters.AddWithValue("lector", _lector.Id);
        comando.Parameters.AddWithValue("contrato", _vigente.Id);
        comando.Parameters.AddWithValue("hoy", hoy ?? _hoy);
        return await comando.ExecuteScalarAsync() is Guid tenant ? tenant : null;
    }

    private static async Task<FuncionInbound> TenantContratistaDelContratoAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion)
    {
        await using var comando = new NpgsqlCommand(
            """
            SELECT pg_get_functiondef(oid), pg_get_userbyid(proowner) || ' ' || COALESCE(proacl::text, '')
            FROM pg_proc
            WHERE oid = 'public.app_inbound_tenant_contratista_del_contrato(uuid,uuid,date)'::regprocedure
            """, conexion, transaccion);
        await using var fila = await comando.ExecuteReaderAsync();
        (await fila.ReadAsync()).Should().BeTrue();
        return new FuncionInbound(fila.GetString(0), fila.GetString(1));
    }

    // La misma línea Inbound para X, Y y Z, pagada por el mismo Pagador TALVEG: el Tenant beneficiario lo sella el contexto.
    private static ProductoContratado LineaInboundVigente() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        PagadorDelLector, TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

    private async Task FinalizarLineaInboundDelLectorAsync()
    {
        await using var contexto = Contexto(_lector.Id);
        var linea = await contexto.ProductosContratados.SingleAsync(p => p.Id == _lineaInbound);
        linea.Finalizar(DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow);
        await contexto.SaveChangesAsync();
    }

    private async Task ComprobarSinLecturaAsync(Guid tenant, Guid usuario, string motivo)
    {
        await using (var contexto = Contexto(tenant, usuario))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            (await lector.AutorizacionDelContratoAsync(_vigente.Id)).Should().BeNull(motivo);
            (await lector.DocumentosAutorizadosAsync(_vigente.Id)).Should().BeEmpty(motivo);
            (await lector.ArchivoAutorizadoAsync(_vigente.Id, _deTrabajador)).Should().BeNull(motivo);
        }

        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty("una lectura que el gate niega no deja traza");
    }

    private async Task<List<AccesoLecturaInbound>> AccesosEnElTenantPropietarioAsync()
    {
        // Identidad propietaria (no sujeta a RLS) y filtro de EF del Tenant de la Empresa contratista.
        await using var contexto = Contexto(_contratista.Id);
        return await contexto.AccesosLecturaInbound.OrderBy(a => a.Tipo).ToListAsync();
    }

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

    // Sin usuario ni usuarioActual: identidad propietaria (siembra y lectura de control). Con cualquiera de los dos:
    // cae_app_runtime con contexto firmado, salvo con propietarioFirmado: identidad propietaria con el mismo contexto firmado,
    // para las funciones que aún no conceden EXECUTE a cae_app_runtime (app_inbound_perfiles_del_contrato hasta la PR 2b).
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, ICurrentUserService? usuarioActual = null,
        bool propietarioFirmado = false, IInterceptor? interceptor = null, List<string>? consultas = null,
        IActorAuditoria? actorAuditoria = null, bool conReintentos = false)
    {
        usuarioActual ??= usuario is { } id ? new CurrentUserServiceFalso(id, Roles.Administrador, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null || propietarioFirmado ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (conReintentos)
                    n.EnableRetryOnFailure(maxRetryCount: 6, maxRetryDelay: TimeSpan.FromSeconds(30), errorCodesToAdd: null);
            });
        if (actorAuditoria is not null)
            opciones.AddInterceptors(new CaeManager.Infrastructure.Auditing.AuditoriaInterceptor(actorAuditoria));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (interceptor is not null)
            opciones.AddInterceptors(interceptor);
        if (consultas is not null)
            opciones.LogTo((evento, _) => evento == RelationalEventId.CommandExecuted,
                datos => consultas.Add(((CommandExecutedEventData)datos).Command.CommandText));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
