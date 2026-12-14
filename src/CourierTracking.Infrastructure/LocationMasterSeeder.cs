using Microsoft.EntityFrameworkCore;
namespace CourierTracking.Infrastructure;
public static class LocationMasterSeeder
{
    public static async Task SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        if (await db.Countries.AnyAsync(ct)) return;
        var india = new Country { Name = "India", Iso2Code = "IN" };
        db.Countries.Add(india);
        var stateData = new (string Name, string Code, string[] Cities)[]
        {
            ("Andhra Pradesh","AP",["Amaravati","Visakhapatnam","Vijayawada","Tirupati"]),
            ("Arunachal Pradesh","AR",["Itanagar","Naharlagun"]),
            ("Assam","AS",["Dispur","Guwahati","Dibrugarh"]),
            ("Bihar","BR",["Patna","Gaya","Muzaffarpur"]),
            ("Chhattisgarh","CG",["Raipur","Bhilai","Bilaspur"]),
            ("Goa","GA",["Panaji","Margao","Vasco da Gama"]),
            ("Gujarat","GJ",["Gandhinagar","Ahmedabad","Surat","Vadodara","Rajkot"]),
            ("Haryana","HR",["Chandigarh","Gurugram","Faridabad","Panipat","Ambala","Hisar","Karnal"]),
            ("Himachal Pradesh","HP",["Shimla","Dharamshala","Manali"]),
            ("Jharkhand","JH",["Ranchi","Jamshedpur","Dhanbad"]),
            ("Karnataka","KA",["Bengaluru","Mysuru","Mangaluru","Hubballi"]),
            ("Kerala","KL",["Thiruvananthapuram","Kochi","Kozhikode"]),
            ("Madhya Pradesh","MP",["Bhopal","Indore","Gwalior","Jabalpur"]),
            ("Maharashtra","MH",["Mumbai","Pune","Nagpur","Nashik","Thane"]),
            ("Manipur","MN",["Imphal"]), ("Meghalaya","ML",["Shillong"]),
            ("Mizoram","MZ",["Aizawl"]), ("Nagaland","NL",["Kohima","Dimapur"]),
            ("Odisha","OD",["Bhubaneswar","Cuttack","Rourkela"]),
            ("Punjab","PB",["Chandigarh","Ludhiana","Amritsar","Jalandhar","Patiala"]),
            ("Rajasthan","RJ",["Jaipur","Jodhpur","Udaipur","Kota","Ajmer","Bikaner","Churu","Sikar","Alwar"]),
            ("Sikkim","SK",["Gangtok"]),
            ("Tamil Nadu","TN",["Chennai","Coimbatore","Madurai","Tiruchirappalli"]),
            ("Telangana","TS",["Hyderabad","Warangal","Karimnagar"]),
            ("Tripura","TR",["Agartala"]),
            ("Uttar Pradesh","UP",["Lucknow","Noida","Ghaziabad","Agra","Kanpur","Varanasi","Prayagraj"]),
            ("Uttarakhand","UK",["Dehradun","Haridwar","Roorkee"]),
            ("West Bengal","WB",["Kolkata","Howrah","Durgapur"]),
            ("Andaman and Nicobar Islands","AN",["Port Blair"]),
            ("Chandigarh","CH",["Chandigarh"]),
            ("Dadra and Nagar Haveli and Daman and Diu","DH",["Daman","Silvassa"]),
            ("Delhi","DL",["New Delhi","Delhi"]),
            ("Jammu and Kashmir","JK",["Srinagar","Jammu"]),
            ("Ladakh","LA",["Leh","Kargil"]),
            ("Lakshadweep","LD",["Kavaratti"]),
            ("Puducherry","PY",["Puducherry","Karaikal"])
        };
        foreach (var entry in stateData)
        {
            var state = new State { Country = india, Name = entry.Name, Code = entry.Code };
            foreach (var cityName in entry.Cities.Distinct(StringComparer.OrdinalIgnoreCase)) state.Cities.Add(new City { Name = cityName });
            india.States.Add(state);
        }
        await db.SaveChangesAsync(ct);
    }
}
