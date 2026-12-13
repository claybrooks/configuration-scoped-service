using Microsoft.AspNetCore.Mvc;

namespace WebApiSample.Controllers;

[ApiController]
[Route("keyed-services")]
[Tags("5. Keyed services")]
public class KeyedServicesController : ControllerBase
{
    [HttpGet("service1")]
    public string GetService1([FromKeyedServices(MyServiceKeys.Service1)] MyService myService) =>
        myService.IsEnabled() ? myService.DoWork() : "Disabled";

    [HttpGet("service2")]
    public string GetService2([FromKeyedServices(MyServiceKeys.Service2)] MyService myService) =>
        myService.IsEnabled() ? myService.DoWork() : "Disabled";
}
