using CourierTracking.Contracts.Api;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages;

public partial class LocationMasters
{
    [Inject] private ICourierApi Api { get; set; } = default!;

    private List<CountryDto> countries=[]; private List<StateDto> states=[]; private List<CityRow> cityRows=[];
    private Guid? countryId; private CityInput model=new(); private bool saving; private string? message,error;
    protected override async Task OnInitializedAsync(){countries=await Api.GetCountriesAsync();countryId=countries.FirstOrDefault(x=>x.Iso2Code=="IN")?.Id;await LoadStates();model.StateId=states.FirstOrDefault()?.Id??Guid.Empty;await LoadCities();}
    private async Task LoadStates(){states=countryId.HasValue?await Api.GetStatesAsync(countryId.Value):[];if(!states.Any(x=>x.Id==model.StateId))model.StateId=states.FirstOrDefault()?.Id??Guid.Empty;}
    private async Task LoadCities()=>cityRows=(await Api.GetCitiesAsync(includeInactive:true)).Select(x=>new CityRow(x.Id,x.Name,x.PostalCode,x.IsActive,x.StateName,x.CountryName)).OrderBy(x=>x.Country).ThenBy(x=>x.State).ThenBy(x=>x.Name).ToList();
    private async Task AddCity(){if(saving)return;saving=true;message=error=null;try{if(!states.Any(x=>x.Id==model.StateId))throw new InvalidOperationException("Select a valid state.");await Api.CreateCityAsync(new CreateCityRequest(model.StateId,model.Name,model.PostalCode));model=new CityInput{StateId=states.FirstOrDefault()?.Id??Guid.Empty};message="City added successfully.";await LoadCities();}catch(Refit.ApiException ex){var apiError=await ex.GetContentAsAsync<CityError>();error=apiError?.Message??"Unable to add city. Please retry.";}catch(Exception ex) when(ex is InvalidOperationException or ArgumentException){error=ex.Message;}finally{saving=false;}}
    private async Task Toggle(Guid id){var city=cityRows.SingleOrDefault(x=>x.Id==id);if(city is null)return;await Api.SetCityActiveAsync(id,!city.IsActive);await LoadCities();}
    private sealed record CityError(string? Message);
    private sealed class CityInput{[System.ComponentModel.DataAnnotations.Required]public Guid StateId{get;set;}[System.ComponentModel.DataAnnotations.Required,System.ComponentModel.DataAnnotations.StringLength(120)]public string Name{get;set;}="";[System.ComponentModel.DataAnnotations.StringLength(12)]public string? PostalCode{get;set;}}
    private sealed record CityRow(Guid Id,string Name,string? PostalCode,bool IsActive,string State,string Country);
}
