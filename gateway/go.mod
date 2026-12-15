module pulstray/gateway

go 1.24

// Intune may issue device CAs with a negative serial number. Go 1.23+ refuses to parse them by default.
godebug x509negativeserial=1
