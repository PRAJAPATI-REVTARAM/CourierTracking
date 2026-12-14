/* CourierTracking - Country / State / City master data upgrade
   Run once against an existing CourierTracking SQL Server database.
   Existing Branch.City text values are retained; Branch.CityId is nullable for backward compatibility.
*/
IF OBJECT_ID(N'dbo.Countries', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Countries(
        Id uniqueidentifier NOT NULL CONSTRAINT PK_Countries PRIMARY KEY,
        Name nvarchar(120) NOT NULL,
        Iso2Code nvarchar(2) NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_Countries_IsActive DEFAULT(1));
    CREATE UNIQUE INDEX IX_Countries_Iso2Code ON dbo.Countries(Iso2Code);
END;
IF OBJECT_ID(N'dbo.States', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.States(
        Id uniqueidentifier NOT NULL CONSTRAINT PK_States PRIMARY KEY,
        CountryId uniqueidentifier NOT NULL,
        Name nvarchar(120) NOT NULL,
        Code nvarchar(10) NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_States_IsActive DEFAULT(1),
        CONSTRAINT FK_States_Countries_CountryId FOREIGN KEY(CountryId) REFERENCES dbo.Countries(Id));
    CREATE UNIQUE INDEX IX_States_CountryId_Code ON dbo.States(CountryId,Code);
END;
IF OBJECT_ID(N'dbo.Cities', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Cities(
        Id uniqueidentifier NOT NULL CONSTRAINT PK_Cities PRIMARY KEY,
        StateId uniqueidentifier NOT NULL,
        Name nvarchar(120) NOT NULL,
        PostalCode nvarchar(12) NULL,
        IsActive bit NOT NULL CONSTRAINT DF_Cities_IsActive DEFAULT(1),
        CONSTRAINT FK_Cities_States_StateId FOREIGN KEY(StateId) REFERENCES dbo.States(Id));
    CREATE UNIQUE INDEX IX_Cities_StateId_Name ON dbo.Cities(StateId,Name);
END;
IF COL_LENGTH('dbo.Branches','City') IS NOT NULL ALTER TABLE dbo.Branches ALTER COLUMN City nvarchar(300) NOT NULL;
IF COL_LENGTH('dbo.Branches','CityId') IS NULL ALTER TABLE dbo.Branches ADD CityId uniqueidentifier NULL;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name='FK_Branches_Cities_CityId')
    ALTER TABLE dbo.Branches ADD CONSTRAINT FK_Branches_Cities_CityId FOREIGN KEY(CityId) REFERENCES dbo.Cities(Id);


IF COL_LENGTH('dbo.Shipments','OriginCityId') IS NULL ALTER TABLE dbo.Shipments ADD OriginCityId uniqueidentifier NULL;
IF COL_LENGTH('dbo.Shipments','DestinationCityId') IS NULL ALTER TABLE dbo.Shipments ADD DestinationCityId uniqueidentifier NULL;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name='FK_Shipments_Cities_OriginCityId')
    ALTER TABLE dbo.Shipments ADD CONSTRAINT FK_Shipments_Cities_OriginCityId FOREIGN KEY(OriginCityId) REFERENCES dbo.Cities(Id);
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name='FK_Shipments_Cities_DestinationCityId')
    ALTER TABLE dbo.Shipments ADD CONSTRAINT FK_Shipments_Cities_DestinationCityId FOREIGN KEY(DestinationCityId) REFERENCES dbo.Cities(Id);

IF NOT EXISTS(SELECT 1 FROM dbo.Countries WHERE Iso2Code='IN')
    INSERT dbo.Countries(Id,Name,Iso2Code,IsActive) VALUES(NEWID(),N'India',N'IN',1);
DECLARE @India uniqueidentifier=(SELECT Id FROM dbo.Countries WHERE Iso2Code='IN');
DECLARE @States TABLE(Code nvarchar(10),Name nvarchar(120));
INSERT @States VALUES
(N'AP',N'Andhra Pradesh'),(N'AR',N'Arunachal Pradesh'),(N'AS',N'Assam'),(N'BR',N'Bihar'),(N'CG',N'Chhattisgarh'),(N'GA',N'Goa'),(N'GJ',N'Gujarat'),(N'HR',N'Haryana'),(N'HP',N'Himachal Pradesh'),(N'JH',N'Jharkhand'),(N'KA',N'Karnataka'),(N'KL',N'Kerala'),(N'MP',N'Madhya Pradesh'),(N'MH',N'Maharashtra'),(N'MN',N'Manipur'),(N'ML',N'Meghalaya'),(N'MZ',N'Mizoram'),(N'NL',N'Nagaland'),(N'OD',N'Odisha'),(N'PB',N'Punjab'),(N'RJ',N'Rajasthan'),(N'SK',N'Sikkim'),(N'TN',N'Tamil Nadu'),(N'TS',N'Telangana'),(N'TR',N'Tripura'),(N'UP',N'Uttar Pradesh'),(N'UK',N'Uttarakhand'),(N'WB',N'West Bengal'),(N'AN',N'Andaman and Nicobar Islands'),(N'CH',N'Chandigarh'),(N'DH',N'Dadra and Nagar Haveli and Daman and Diu'),(N'DL',N'Delhi'),(N'JK',N'Jammu and Kashmir'),(N'LA',N'Ladakh'),(N'LD',N'Lakshadweep'),(N'PY',N'Puducherry');
INSERT dbo.States(Id,CountryId,Name,Code,IsActive)
SELECT NEWID(),@India,s.Name,s.Code,1 FROM @States s
WHERE NOT EXISTS(SELECT 1 FROM dbo.States x WHERE x.CountryId=@India AND x.Code=s.Code);
DECLARE @Cities TABLE(StateCode nvarchar(10),Name nvarchar(120));
INSERT @Cities VALUES
(N'AP',N'Amaravati'),(N'AP',N'Visakhapatnam'),(N'AP',N'Vijayawada'),(N'AP',N'Tirupati'),
(N'AR',N'Itanagar'),(N'AR',N'Naharlagun'),(N'AS',N'Dispur'),(N'AS',N'Guwahati'),(N'AS',N'Dibrugarh'),
(N'BR',N'Patna'),(N'BR',N'Gaya'),(N'BR',N'Muzaffarpur'),(N'CG',N'Raipur'),(N'CG',N'Bhilai'),(N'CG',N'Bilaspur'),
(N'GA',N'Panaji'),(N'GA',N'Margao'),(N'GJ',N'Gandhinagar'),(N'GJ',N'Ahmedabad'),(N'GJ',N'Surat'),(N'GJ',N'Vadodara'),(N'GJ',N'Rajkot'),
(N'HR',N'Chandigarh'),(N'HR',N'Gurugram'),(N'HR',N'Faridabad'),(N'HR',N'Panipat'),(N'HR',N'Ambala'),(N'HR',N'Hisar'),(N'HR',N'Karnal'),
(N'HP',N'Shimla'),(N'HP',N'Dharamshala'),(N'HP',N'Manali'),(N'JH',N'Ranchi'),(N'JH',N'Jamshedpur'),(N'JH',N'Dhanbad'),
(N'KA',N'Bengaluru'),(N'KA',N'Mysuru'),(N'KA',N'Mangaluru'),(N'KA',N'Hubballi'),(N'KL',N'Thiruvananthapuram'),(N'KL',N'Kochi'),(N'KL',N'Kozhikode'),
(N'MP',N'Bhopal'),(N'MP',N'Indore'),(N'MP',N'Gwalior'),(N'MP',N'Jabalpur'),(N'MH',N'Mumbai'),(N'MH',N'Pune'),(N'MH',N'Nagpur'),(N'MH',N'Nashik'),(N'MH',N'Thane'),
(N'MN',N'Imphal'),(N'ML',N'Shillong'),(N'MZ',N'Aizawl'),(N'NL',N'Kohima'),(N'NL',N'Dimapur'),(N'OD',N'Bhubaneswar'),(N'OD',N'Cuttack'),(N'OD',N'Rourkela'),
(N'PB',N'Chandigarh'),(N'PB',N'Ludhiana'),(N'PB',N'Amritsar'),(N'PB',N'Jalandhar'),(N'PB',N'Patiala'),
(N'RJ',N'Jaipur'),(N'RJ',N'Jodhpur'),(N'RJ',N'Udaipur'),(N'RJ',N'Kota'),(N'RJ',N'Ajmer'),(N'RJ',N'Bikaner'),(N'RJ',N'Churu'),(N'RJ',N'Sikar'),(N'RJ',N'Alwar'),
(N'SK',N'Gangtok'),(N'TN',N'Chennai'),(N'TN',N'Coimbatore'),(N'TN',N'Madurai'),(N'TN',N'Tiruchirappalli'),(N'TS',N'Hyderabad'),(N'TS',N'Warangal'),(N'TS',N'Karimnagar'),
(N'TR',N'Agartala'),(N'UP',N'Lucknow'),(N'UP',N'Noida'),(N'UP',N'Ghaziabad'),(N'UP',N'Agra'),(N'UP',N'Kanpur'),(N'UP',N'Varanasi'),(N'UP',N'Prayagraj'),
(N'UK',N'Dehradun'),(N'UK',N'Haridwar'),(N'UK',N'Roorkee'),(N'WB',N'Kolkata'),(N'WB',N'Howrah'),(N'WB',N'Durgapur'),
(N'AN',N'Port Blair'),(N'CH',N'Chandigarh'),(N'DH',N'Daman'),(N'DH',N'Silvassa'),(N'DL',N'New Delhi'),(N'DL',N'Delhi'),(N'JK',N'Srinagar'),(N'JK',N'Jammu'),(N'LA',N'Leh'),(N'LA',N'Kargil'),(N'LD',N'Kavaratti'),(N'PY',N'Puducherry'),(N'PY',N'Karaikal');
INSERT dbo.Cities(Id,StateId,Name,IsActive)
SELECT NEWID(),s.Id,c.Name,1 FROM @Cities c JOIN dbo.States s ON s.CountryId=@India AND s.Code=c.StateCode
WHERE NOT EXISTS(SELECT 1 FROM dbo.Cities x WHERE x.StateId=s.Id AND x.Name=c.Name);
GO
