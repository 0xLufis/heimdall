FROM python:3.11-slim

WORKDIR /app

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

# Copy simulator files and protobuf bindings
COPY proto/ proto/
COPY fleet_simulator.py .
COPY station_model.py plc_encoding.py topology.py mqtt_transport.py agent_lifecycle.py maintenance.py backend_client.py report_coverage.py sim_env.py ./
COPY dataset_loader.py .
COPY mock_cmi_runner.py .

ENTRYPOINT ["python", "-u", "fleet_simulator.py"]