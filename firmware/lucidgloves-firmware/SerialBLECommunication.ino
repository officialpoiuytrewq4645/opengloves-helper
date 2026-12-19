//only compiles if BLESerial is set because it won't compile for a non-compatible board
#if COMMUNICATION == COMM_BLESERIAL
#include <NimBLEDevice.h>
#define   CONFIG_BT_NIMBLE_PINNED_TO_CORE   1 //Pins NimBLE to core 1
static NimBLEServer* pServer;
static NimBLECharacteristic* bleTxCharacteristic; //glove -> host (notify)
static NimBLECharacteristic* bleRxCharacteristic; //host -> glove (write)

//Every write from the host is queued here as it arrives. Reading the characteristic's value from the main loop
//lost commands: Windows bundles several writes into one connection event, and each overwrote the last.
#define BLE_RX_QUEUE_LENGTH 16
static char bleRxQueue[BLE_RX_QUEUE_LENGTH][COMMAND_BUFFER_SIZE];
static volatile int bleRxHead = 0, bleRxTail = 0;
static portMUX_TYPE bleRxLock = portMUX_INITIALIZER_UNLOCKED;

class BLESerialCommunication : public ICommunication {
  private:
    bool m_isOpen;

  public:
    BLESerialCommunication() {
      m_isOpen = false;
    }

    //NimBLE-Arduino 2.x callback signatures (the 1.x ones silently never fire on 2.x)
    class ServerCallbacks: public NimBLEServerCallbacks {
      void onConnect(NimBLEServer* pServer, NimBLEConnInfo& connInfo) override {
          #ifdef NEOPIXEL
          neopixelWrite(DEBUG_LED,0,RGB_BRIGHTNESS,0); // Green
          #endif
      };
      void onDisconnect(NimBLEServer* pServer, NimBLEConnInfo& connInfo, int reason) override {
          #ifdef NEOPIXEL
          neopixelWrite(DEBUG_LED,0,0,RGB_BRIGHTNESS); // Blue
          #endif
          NimBLEDevice::startAdvertising(); //be findable again straight away
      };
    };

    //runs in the NimBLE task for every write; a write can hold several lines
    class RxCallbacks: public NimBLECharacteristicCallbacks {
      void onWrite(NimBLECharacteristic* characteristic, NimBLEConnInfo& connInfo) override {
        std::string value = characteristic->getValue();
        size_t start = 0;
        while (start < value.size()){
          size_t end = value.find_first_of("\r\n", start);
          if (end == std::string::npos) end = value.size();
          size_t length = end - start;
          if (length >= COMMAND_BUFFER_SIZE) length = COMMAND_BUFFER_SIZE - 1;
          if (length > 0){
            portENTER_CRITICAL(&bleRxLock);
            int next = (bleRxHead + 1) % BLE_RX_QUEUE_LENGTH;
            if (next != bleRxTail){ //full = drop the newest (16 pending commands means the loop is stuck anyway)
              memcpy(bleRxQueue[bleRxHead], value.data() + start, length);
              bleRxQueue[bleRxHead][length] = 0;
              bleRxHead = next;
            }
            portEXIT_CRITICAL(&bleRxLock);
          }
          start = end + 1;
        }
      }
    };

    bool isOpen(){
      return m_isOpen;
    }

    void start(){
      NimBLEDevice::init(BTSERIAL_DEVICE_NAME);
      //packets are ~90 bytes (more in raw mode); the 23 byte default MTU would truncate every notification
      NimBLEDevice::setMTU(517);
      pServer = NimBLEDevice::createServer();
      pServer->setCallbacks(new ServerCallbacks());
      NimBLEService *pService = pServer->createService("6E400001-B5A3-F393-E0A9-E50E24DCCA9E"); //Main service
      bleRxCharacteristic = pService->createCharacteristic("6E400002-B5A3-F393-E0A9-E50E24DCCA9E", NIMBLE_PROPERTY::WRITE | NIMBLE_PROPERTY::WRITE_NR);
      bleRxCharacteristic->setCallbacks(new RxCallbacks());
      bleTxCharacteristic = pService->createCharacteristic("6E400003-B5A3-F393-E0A9-E50E24DCCA9E", NIMBLE_PROPERTY::READ | NIMBLE_PROPERTY::NOTIFY);
      pService->start();
      //an advertisement holds 31 bytes: flags (3) + the 128-bit service UUID (18) leave no room for the name,
      //and NimBLE then refuses to advertise at all. The name goes in the scan response instead.
      NimBLEAdvertising *pAdvertising = NimBLEDevice::getAdvertising(); // create advertising instance
      pAdvertising->enableScanResponse(true);
      NimBLEAdvertisementData advertisementData;
      advertisementData.setFlags(BLE_HS_ADV_F_DISC_GEN | BLE_HS_ADV_F_BREDR_UNSUP);
      advertisementData.addServiceUUID(pService->getUUID()); // tell advertising the UUID of our service
      pAdvertising->setAdvertisementData(advertisementData);
      NimBLEAdvertisementData scanResponseData;
      scanResponseData.setName(BTSERIAL_DEVICE_NAME);
      pAdvertising->setScanResponseData(scanResponseData);
      pAdvertising->start(); // start advertising
      #if BT_ECHO
      Serial.println("The device started, now you can pair it with bluetooth!");
      #endif
      #ifdef NEOPIXEL
      neopixelWrite(DEBUG_LED,0,0,RGB_BRIGHTNESS); // Blue
      #endif
      m_isOpen = true;
    }

    void output(char* data){
      if(pServer->getConnectedCount()) {
        bleTxCharacteristic->setValue((uint8_t*)data, strlen(data));
        bleTxCharacteristic->notify();
      }
      #if BT_ECHO
      Serial.print(data);
      Serial.flush();
      #endif
    }

    //next queued line from the host, oldest first
    bool readData(char* input){
      bool found = false;
      portENTER_CRITICAL(&bleRxLock);
      if (bleRxTail != bleRxHead){
        memcpy(input, bleRxQueue[bleRxTail], COMMAND_BUFFER_SIZE);
        bleRxTail = (bleRxTail + 1) % BLE_RX_QUEUE_LENGTH;
        found = true;
      }
      portEXIT_CRITICAL(&bleRxLock);
      return found;
    }
};
#endif
