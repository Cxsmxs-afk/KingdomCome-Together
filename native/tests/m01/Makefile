.PHONY: check
check:
	@set -eu; exe=$$(mktemp); trap 'rm -f "$$exe"' EXIT; \
	$(CXX) -std=c++17 -O2 -ffunction-sections -fdata-sections -Wl,--gc-sections \
	    -Iplatform -I../ff-platform submit.cpp -o "$$exe"; "$$exe"
