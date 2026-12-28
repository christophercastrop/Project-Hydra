using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

// Cada sujeto se resuelve solo con sus documentos: la lista de toda la plantilla tiene que ser la suma de las listas
// que saldrían si cada Trabajador, y la Empresa propia, estuvieran solos en el Tenant TEC.
public partial class ObtenerRequerimientosTecQueryTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task La_lista_de_toda_la_plantilla_coincide_con_la_de_cada_sujeto_por_separado(int semilla, bool conVeredictos)
    {
        SembrarVariado(new Random(semilla), trabajadores: 25);

        var juntos = await Leer(conVeredictos: conVeredictos);

        juntos.Select(f => f.SujetoId).Distinct().Should().HaveCount(26, "control: la siembra da filas a los 25 Trabajadores y a la Empresa");
        juntos.Should().Contain(f => f.DocumentosVigentes > 1, "control: hay sujetos con varios originales vigentes del mismo tipo");
        if (conVeredictos)
        {
            juntos.Should().Contain(f => f.OriginalParaCotejo != null, "control: hay referencias a originales que comparar");
            juntos.Should().Contain(f => f.Veredicto != null && f.Veredicto.Estado == EstadoVeredictoTec.Aceptada);
            juntos.Should().Contain(f => f.Veredicto != null && f.Veredicto.Estado == EstadoVeredictoTec.Rechazada);
        }

        foreach (var grupo in juntos.GroupBy(f => f.SujetoId))
        {
            var solo = await HandlerSoloCon(grupo.Key).Handle(new ObtenerRequerimientosTecQuery(conVeredictos), CancellationToken.None);
            Volcar(solo.Where(f => f.SujetoId == grupo.Key)).Should().Be(Volcar(grupo));
        }
    }

    // La baja con veredicto es la única vía por la que llega un original de una Empresa que no es la propia.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_original_de_baja_solo_acredita_a_la_Empresa_a_la_que_pertenece(bool esDeLaPropia)
    {
        var otra = Empresa.CrearComoContraparte("Montajes Ebro S.L.", "B12345674");
        _empresas.ListaEmpresas.Add(otra);
        var requisito = Requisito(_seguro.Nombre, "Empresa");
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _seguro, VigenciaDocumento.NoCaduca);
        var baja = Documento.DeEmpresa(esDeLaPropia ? _propia.Id : otra.Id, _seguro.Id, _hoy.AddMonths(-1), VigenciaDocumento.VenceEl(_hoy.AddDays(90)), "clave-original");
        Veredicto(requisito, baja, EstadoVeredictoTec.Aceptada, Validada);
        _veredictos.Bajas[baja.Id] = new(baja.TipoDocumentoId, null, baja.EmpresaId, baja.CreadoEnUtc);

        var fila = (await Leer()).Single();

        fila.SujetoId.Should().Be(_propia.Id);
        fila.DocumentosVigentes.Should().Be(0, "el documento del Trabajador, aunque sea de ese tipo, no es de la Empresa");
        if (esDeLaPropia)
        {
            fila.Veredicto!.DocumentoOrigenId.Should().Be(baja.Id);
            fila.DocumentoVencimiento.Should().Be(_hoy.AddDays(90));
        }
        else
        {
            fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
            fila.Veredicto.Should().BeNull();
            fila.DocumentoVencimiento.Should().BeNull();
        }
    }

    private ObtenerRequerimientosTecQueryHandler HandlerSoloCon(Guid sujetoId)
    {
        var asignaciones = new AsignacionesContratoQueryContextFalso();
        asignaciones.Asignaciones.AddRange(_asignaciones.Asignaciones.Where(a => a.TrabajadorId == sujetoId));
        var documentos = new DocumentosQueryContextFalso();
        documentos.ListaDocumentos.AddRange(_documentos.ListaDocumentos.Where(d => d.TrabajadorId == sujetoId || d.EmpresaId == sujetoId));
        var veredictos = new LectorVeredictosTecFalso();
        foreach (var fila in _veredictos.Filas.Where(f => _sujetoDe[f.DocumentoOrigenId] == sujetoId))
            veredictos.Filas.Add(fila);
        foreach (var (id, anterior) in _veredictos.Anteriores.Where(a => _sujetoDe[a.Key] == sujetoId))
            veredictos.Anteriores[id] = anterior;
        foreach (var (id, baja) in _veredictos.Bajas.Where(b => _sujetoDe[b.Key] == sujetoId))
            veredictos.Bajas[id] = baja;
        return new(new LectorRequerimientosTecFalso(_requisitos, _tenantTce), asignaciones, _trabajadores, _empresas, _tipos, documentos,
            _configuracion, new CurrentUserServiceFalso(Guid.NewGuid(), Administrador), new AutorizacionInboundQuePermite(), veredictos);
    }

    private readonly Dictionary<Guid, Guid> _sujetoDe = [];

    /// <summary>Contratos con y sin reingreso, dos niveles, tipos homónimos, cadenas de sustitución, bajas, veredictos y revisiones.</summary>
    private void SembrarVariado(Random azar, int trabajadores)
    {
        var epi = new TipoDocumento("Entrega de EPI", null, false, 3, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        var epiHomonimo = new TipoDocumento("Entrega de EPI", null, false, 4, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.AddRange([epi, epiHomonimo]);
        var plantilla = Enumerable.Range(0, trabajadores)
            .Select(i => Trabajador.DeEmpresa(_propia.Id, $"Nombre{i}", $"Apellido{i}", $"PAS{i:00000}")).ToList();
        _trabajadores.ListaTrabajadores.AddRange(plantilla);

        TratamientoRequisitosReingreso?[] tratamientos = [null, TratamientoRequisitosReingreso.Conservar, TratamientoRequisitosReingreso.Limpiar];
        foreach (var tratamiento in tratamientos)
        {
            var contrato = Guid.NewGuid();
            foreach (var (tipo, entidad) in new[] { (_formacion, "Trabajador"), (epi, "Trabajador"), (_seguro, "Empresa") })
            {
                var primero = Requisito(tipo.Nombre, entidad, contrato) with
                {
                    TratamientoReingreso = tratamiento,
                    ReingresoEnUtc = tratamiento is null ? null : Validada.AddDays(-20)
                };
                _requisitos.Add(primero);
                if (azar.Next(2) == 0)
                    _requisitos.Add(primero with
                    {
                        RequisitoId = Guid.NewGuid(),
                        CapaPlantilla = "PorActividad",
                        VigenciaMeses = 6,
                        NoAplicaSujetoIds = entidad == "Trabajador" ? [plantilla[azar.Next(trabajadores)].Id] : null
                    });
            }
            Asignar(contrato, trabajadores: [.. plantilla]);
        }

        foreach (var trabajador in plantilla)
            foreach (var tipo in new[] { _formacion, epi, epiHomonimo })
                SembrarOriginales(azar, trabajador.Id, vigencia =>
                    Documento.DeTrabajador(trabajador.Id, tipo.Id, _hoy.AddDays(-azar.Next(1, 90)), vigencia, "clave-original"));
        SembrarOriginales(azar, _propia.Id, vigencia => Documento.DeEmpresa(_propia.Id, _seguro.Id, _hoy.AddDays(-azar.Next(1, 90)), vigencia, "clave-original"));
    }

    private void SembrarOriginales(Random azar, Guid sujetoId, Func<VigenciaDocumento, Documento> crear)
    {
        var alta = typeof(EntidadBase).GetProperty(nameof(EntidadBase.CreadoEnUtc))!;
        Documento? previo = null;
        for (var i = azar.Next(4); i > 0; i--)
        {
            var original = crear(azar.Next(4) switch
            {
                0 => VigenciaDocumento.NoCaduca,
                1 => VigenciaDocumento.SinConfirmar,
                _ => VigenciaDocumento.VenceEl(_hoy.AddDays(azar.Next(0, 200)))
            });
            // Pocos valores distintos, para que haya empates que solo deshace el Id.
            alta.SetValue(original, Validada.AddDays(-10 * azar.Next(1, 5)));
            if (azar.Next(4) == 0)
                original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
            _sujetoDe[original.Id] = sujetoId;
            _documentos.ListaDocumentos.Add(original);
            var enlazado = previo is not null && azar.Next(2) == 0;
            if (enlazado)
                previo!.SustituirPor(original, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

            _veredictos.Anteriores[original.Id] = enlazado ? previo!.Id : null;
            var conVeredicto = false;
            foreach (var requisito in _requisitos.Where(r => r.Entidad == (original.EmpresaId is null ? "Trabajador" : "Empresa"))
                         .DistinctBy(r => (r.ContratoAccesoId, r.TipoDocumentoId)).Where(_ => azar.Next(3) > 0))
            {
                conVeredicto = true;
                Veredicto(requisito, original, azar.Next(3) == 0 ? EstadoVeredictoTec.Rechazada : EstadoVeredictoTec.Aceptada,
                    Validada.AddHours(azar.Next(100)), anterior: enlazado ? previo!.Id : null);
                if (azar.Next(4) == 0)
                    _veredictos.Filas[^1] = _veredictos.Filas[^1] with
                    {
                        Revisiones = [new(requisito.RequisitoId, (EstadoRevisionNivelTec)azar.Next(Enum.GetValues<EstadoRevisionNivelTec>().Length),
                            Rechazada.AddHours(azar.Next(100)), azar.Next(2) == 0)]
                    };
            }
            if (conVeredicto && azar.Next(6) == 0)
            {
                _documentos.ListaDocumentos.Remove(original);
                _veredictos.Bajas[original.Id] = new(original.TipoDocumentoId, original.TrabajadorId, original.EmpresaId, original.CreadoEnUtc);
                previo = null;
            }
            else
                previo = original;
        }
    }

    /// <summary>Todo el contenido, también lo interno y las fechas que la igualdad de las referencias ignora a propósito.</summary>
    private static string Volcar(object? valor)
    {
        var texto = new StringBuilder();
        Escribir(valor);
        return texto.ToString();

        void Escribir(object? v)
        {
            if (v is IEnumerable lista and not string)
            {
                foreach (var elemento in lista)
                {
                    Escribir(elemento);
                    texto.Append('\n');
                }
            }
            else if (v is DateTime fecha)
                texto.Append(fecha.ToString("O", CultureInfo.InvariantCulture));
            else if (v is not null && !v.GetType().IsEnum && v.GetType().Namespace?.StartsWith("CaeManager", StringComparison.Ordinal) == true)
            {
                foreach (var propiedad in v.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                             .Where(p => p.Name != "EqualityContract" && p.GetIndexParameters().Length == 0))
                {
                    texto.Append(propiedad.Name).Append('=');
                    Escribir(propiedad.GetValue(v));
                    texto.Append(';');
                }
            }
            else
                texto.Append(v);
        }
    }
}
